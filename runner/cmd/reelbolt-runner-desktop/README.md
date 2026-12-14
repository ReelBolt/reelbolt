# reelbolt-runner-desktop

The ReelBolt desktop runner: the daemon from `runner/` with a system tray and a window around it.
This directory is **its own Go module**, and that is the load-bearing decision here — see "Why a
separate module" below.

Almost nothing is in this directory. What the tray says, which rows its menu has, what a button
does and which state a machine is in all live in `runner/internal/ui`, where they are plain Go and
are unit-tested. This module is the Wails host: it builds the application, the tray and the window
and mounts the shell's local API. A tray whose contents were decided here could disagree with the
window, which is the one thing this design exists to prevent.

## Why a separate module

Wails v3 is a **cgo** build. On Linux it needs `gtk4` and `webkitgtk-6.0` through pkg-config; on
Windows it needs **nothing**: it builds with `CGO_ENABLED=0` (see "Windows" below). A Go module's dependencies are resolved as a whole, so adding
`github.com/wailsapp/wails/v3` to `runner/go.mod` would make `go vet ./...` in `runner/` fail on
any machine without a GUI stack — which is every CI runner this repository has, and the machine this
WP was written on.

A nested module is excluded from the parent's `./...`, so:

| Command | where | needs a GUI toolchain |
| --- | --- | --- |
| `go vet ./...` / `go test ./... -race` in `runner/` | the daemon, the governor, the shell | no |
| `go build ./...` in this directory | the tray and the window | yes |

Pinned: **`github.com/wailsapp/wails/v3 v3.0.0-beta.28`** — decision D17's "Wails v3 pinned to an
exact beta". It was still a beta on 2026-10-05, the day D17 was approved, and it still is.

## Building

```sh
node runner/cmd/reelbolt-runner-desktop/build.mjs    # vite build -> runner/frontend/dist -> ./dist
cd runner/cmd/reelbolt-runner-desktop
go build -o reelbolt-runner-desktop .
```

On Debian/Ubuntu, install `build-essential pkg-config libgtk-4-dev libwebkitgtk-6.0-dev` first. On
Alpine (which is what the container below uses): `build-base pkgconf gtk4.0-dev webkit2gtk-6.0-dev`.

A compile-and-vet check that needs no desktop, used while writing this and safe to re-run:

```sh
docker run --rm -v "$PWD:/src" -v reelforge-go-modcache:/go/pkg/mod \
  -w /src/runner/cmd/reelbolt-runner-desktop -e GOFLAGS= golang:1.27-alpine sh -c '
    apk add --no-cache build-base pkgconf gtk4.0-dev webkit2gtk-6.0-dev || exit 1
    gofmt -l . && go vet ./... && go build -o /tmp/desktop . && ls -la /tmp/desktop'
```

`dist/` is not committed: only a `.gitkeep`, so `go:embed all:dist` always compiles. A binary built
without it still runs and the window says what to run.

**The Alpine recipe above is a check, never a build.** It answers "does this compile and vet", quickly,
without a desktop. Do not ship what it produces: Alpine links musl and Alpine's webview, so the binary
will not run on a Debian/Ubuntu machine at all. For an artifact someone installs, use

```sh
runner/build/desktop-local.sh          # daemon + tray, .deb + tarball, built on Ubuntu 24.04
```

which compiles inside a pinned `ubuntu:24.04` container (no GUI toolchain or root needed on the host)
and packages the result. See `runner/build/README.md` → "Building the Linux desktop app locally".

**Runtime dependencies.** What the *build* needs is `build-essential pkg-config libgtk-4-dev
libwebkitgtk-6.0-dev`. What the resulting *binary* needs at runtime is `libgtk-4-1` and
`libwebkitgtk-6.0-4`: Wails v3 beta.28 uses webkitgtk-**6.0**, not webkit2gtk-4.1, and it links no
appindicator. `runner/build/linux/nfpm.yaml` used to name the wrong pair.

**Media codecs.** `libgtk-4-1` and `libwebkitgtk-6.0-4` alone are not enough for the local editor: on a
clean Ubuntu 24.04 install the webview has WebGL2 but no H.264/AAC decoding (`VideoDecoder`,
`AudioDecoder`, `MediaSource` and `<video>` all report unsupported). Adding `gstreamer1.0-libav` and
`gstreamer1.0-plugins-good` (the `.deb` should depend on both) made H.264 baseline and AAC decode, MediaSource,
`<video>` playback and the VideoFrame-to-WebGL upload all pass with the probe in `tools/local-editor-probe`.
`gstreamer1.0-plugins-bad` was not needed for those. A container has no GPU of its own; the
check ran with the host render node passed through and WebKit reports a masked renderer string, so
whether WebGL2 is software-rendered is not distinguishable from the result.


## Two build modes that must never be used

Wails opens a TCP listener in exactly two places, and both would break the runner's "no listening
sockets" property:

- **`-tags server`** turns the app into an HTTP server with no native window
  (`application_server.go` calls `net.Listen`).
- **The built-in MCP server** (`mcp_enabled.go`) does the same.

The normal desktop build calls neither. `runner/TESTING.md` has the `lsof`/`netstat` check that
catches a regression here.

## How the window talks to the shell

`application.ServiceOptions.Route` mounts an `http.Handler` on the **internal asset server**, which
serves the webview's requests *inside the process* — it is not a port. `runner/internal/ui`'s
`Handler` implements four routes:

| Route | Method | What it is |
| --- | --- | --- |
| `/view` | GET | the whole document the tray and the window render |
| `/menu` | GET | the tray menu for the current view, as data |
| `/do` | POST | one action: the same `App.Do` switch the tray uses |
| `/settings` | POST | a patch of `runner.json` (slots, channel, auto-update, login item) |
| `/pairing` | GET/POST/DELETE | the first-run wizard's device-flow state |
| `/telemetry/preview` | GET | the exact crash and job-failure documents E11 would send, built from this machine |

`apiService.ServeHTTP` normalises a leading `/api`, because whether the asset server strips the
`Route` prefix is an implementation detail this binary must not depend on.

## Windows

Built on Linux by `runner/build/windows/build-binaries.sh` (inside the pinned container from
`runner/build/windows/run-in-container.sh`), not on a Windows runner. The module's `go` directive must be at least the runner module's (`go 1.27.0`, reached through `replace`),
or a plain `go build` stops with "updates to go.mod needed"; keep them equal and run `go mod tidy`.

## What was verified, and what was not

Verified on the machine this WP was written on (headless Linux, no desktop):

- the module **builds** (a 17.8 MB binary) and **vets** clean against the pinned Wails beta, with
  `gtk4` and `webkitgtk-6.0` installed;
- `gofmt -l .` is empty;
- `GOOS=windows GOARCH=amd64 go build` of the **runner module** succeeds, so the Windows-only files
  compile;
- the Wails host itself cross-builds for Windows on Linux with `CGO_ENABLED=0` and
  `-ldflags "-H=windowsgui"`: `file` reports `PE32+ executable for MS Windows (GUI), x86-64`
  (14.8 MB, runner-distribution T-002, 2026-10-26). Wails v3 beta.28 is pure Go on Windows
  (WebView2 through syscall loaders), so MinGW is not needed for Go; it is only used for the bundled
  ffmpeg. `runner/build/windows/build-binaries.sh` is the build.

Not verified, and stated rather than implied:

- **the tray, the window and the login item were never displayed or clicked.** No desktop session
  was started;
- **no Windows binary was ever run**;
- **no real gateway was involved**: pairing is unit-tested against the client's error mapping;
- the exact shape of Wails' `Route` mounting, and whether a click on a tray menu item arrives on
  the right goroutine, are read from the pinned source rather than observed.

`runner/TESTING.md` is the manual script that closes those gaps on a real desktop.

## The Editor window

The tray has three extra rows: "Open editor", "Open folder" and "Engine: <state>" (the state only, never a token).
The window has the same "Open editor" action as a button in its sidebar. Both send `open-editor` to `App.Do`; the view's `editor` field carries whether it can be pressed and why not.

"Open editor" is enabled whenever the engine is stopped, failed or ready (not while it is starting); one click starts the local engine if it is not running (the row then shows `starting`, a second click does nothing) and a click after a failure retries. It starts the engine (`reelbolt-engine serve --root <folder> --ui <dir> --port 0`),
reuses a running engine of the same user when `<root>/.reelbolt/engine.json` passes the checks in `runner/internal/ui/engine.go`
(loopback address, a regular `0600` file you own opened without following links, the process image is the engine binary, and the
engine answers the challenge with a proof derived from its token; Windows always starts a fresh engine), asks the engine for a
single-use code over the bearer channel and opens `<url>/app/bootstrap?code=...&next=/app/editor/local/?project=<id>&timeline=<id>`.
The engine sets the session cookie and redirects. The code and the token are never logged or shown. The window opens the first
project's first timeline; the hub comes later.

Settings (no silent fallback; a missing one is a named error on stderr and in the tray status):

| Variable | Meaning |
| --- | --- |
| `REELBOLT_ENGINE_PATH` | the `reelbolt-engine` binary |
| `REELBOLT_EDITOR_UI_DIR` | the exported editor (`web/.local-editor-out`) |
| `REELBOLT_ROOT` | the ReelBolt folder, default `~/ReelBolt` |

Error codes: `engine_path_missing`, `engine_not_found`, `ui_dir_missing`, `ui_dir_not_found`, `ui_dir_incomplete` (no `editor/local/index.html`), `engine_start_failed`,
`handshake_timeout`, `handshake_invalid`, `engine_exited`, `no_project`, `no_timeline`, `bootstrap_failed`, `engine_answer_invalid`.

Not packaged yet: the engine binary and the editor bundle in the runner release, and auto-update. The cookie route
(`POST /api/public/v1/ui/bootstrap-code`, `GET /app/bootstrap`) is built by the engine team; until it ships "Open editor" fails with `bootstrap_failed`.
Every failure shows its code in the tray row ("Engine: ready (no_timeline)") and in a dialog with a plain sentence and the code (no secret). A reused engine that was started without the editor is refused with `engine_without_ui`.

### Security notes for review

- The Editor window is a separate process: the same binary started with `-editor-window` by the tray app. It registers no Wails
  services and no tray, serves no assets, and reads one line (the bootstrap URL, checked to be a loopback `/app/bootstrap` address)
  from its standard input, so the code is never in argv or the environment. A test (`editor_window_test.go`) asserts zero services.
- Logging: the window process gives Wails a logger that writes nothing (tested), so the start URL with its single-use code is not
  printed by Wails. The shell's own stderr lines carry error codes only.
- Navigation: Wails v3.0.0-beta.28 has no pre-navigation hook, its load events carry no URL, and `ExecJS` runs only after the Wails
  runtime has loaded (never on an engine page). The guard is therefore load-based and Linux only: after the first page load, any
  further full page load (`WindowLoadStarted`) returns the window to the editor address it was opened with (`ui.NavGuard`, tested).
  The editor navigates client-side, so its own routes do not trigger it. Not blocked: the foreign page is visible until the
  load event fires, and nothing is blocked before it. On Windows there is no guard, because WebView2's events also fire for
  same-document navigations and carry no URL here, so the same rule would break the editor's own routing; `ui.NavigationAllowed` is
  the tested origin rule for when a hook exists.
- Popups: WebKitGTK refuses `window.open` because Wails v3.0.0-beta.28 connects no handler for the webview's `create` signal
  (`grep -n '"create"' pkg/application/linux_cgo.go` in the Wails module finds nothing). This needs a display, so it is not a unit
  test: check it by hand on Linux by opening the editor and running `window.open("https://example.com")` in a page script, and
  re-check after every Wails upgrade. Wails does not handle WebView2's new-window request, so on Windows a popup is not denied.
- The engine's CSP (`form-action 'self'`, `frame-ancestors 'none'`) and the bundle check limit what a page can do. The check is
  `TestEditorBundleHasNoForeignOrigins` (`runner/internal/ui/bundle_test.go`): it scans `web/.local-editor-out` (or the folder in
  `REELBOLT_EDITOR_BUNDLE`; skipped when not built) for absolute links, form actions and meta refresh in the HTML and for any
  `http(s)://` host outside an allowlist in the HTML, JS, CSS and JSON. The allowlist holds only strings the framework and
  libraries contain and never fetch: XML and SVG namespaces (w3.org), license and error-text links (github.com, nextjs.org,
  react.dev, reactflow.dev, mantine.dev, scripts.sil.org, openfontlicense.org) and codec names (webmproject.org,
  aomediacodec.github.io, adobe.com).
- Timelines: the engine has no timeline list route yet, so the shell remembers one timeline per project (a small file under
  the user cache folder), checks it with `timelines.get` and creates "Timeline 1" through the public API when none is
  remembered or the engine answers 404 for it. Any other answer (network, 5xx, 401, unreadable) is shown as
  `engine_answer_invalid`, creates nothing and keeps the remembered timeline. Remove `TimelineMemory` in `runner/internal/ui/editor.go` when the list route exists.
- Real engine: `TestRealEngineEditorLaunch` (opt-in, needs `REELBOLT_ENGINE_PATH` and `REELBOLT_EDITOR_UI_DIR`) starts, reuses
  and launches against the real engine and checks the bootstrap redirect, the cookie attributes, code reuse and the editor and
  capabilities answers. CI runs the bundle check as a gate (`REELBOLT_EDITOR_BUNDLE_REQUIRED=1` makes a missing bundle fail).

On Windows the editor window is a dedicated WebView2 host (`internal/editorhost`, no cgo) rather than a Wails window: it cancels every navigation, frame navigation and redirect that `ui.NavigationAllowed` refuses, opens no popup, disables host objects, web messages, developer tools and context menus, keeps its WebView2 data in a per-user folder with an owner-only ACL, and shows no page at all if any of that cannot be set up (`editor_window_lockdown_failed`). The tray offers "Open editor" on Windows only when the WebView2 runtime is present; without it the window process refuses `-editor-window` with `editor_window_unsupported`. The Linux tests cover the decisions; the native code has never run on Windows until the `local-editor-windows-navigation` workflow passes. Details: `docs/design/local-editor-windows-window.md`.

Residuals, by platform (the first three are packaging conditions, not blockers for the code on this branch):

| What | Linux | Windows |
| --- | --- | --- |
| Block a navigation before it happens | no: Wails has no hook; the load-event guard returns the window home after the load | no: no guard at all; options and the check workflow are in `docs/design/local-editor-windows-window.md` |
| Deny popups | yes (manual check above) | no |
| Window process has no services | yes (tested) | yes (same code, not run) |
| Engine reuse | yes | never reuses; always starts a fresh engine |
| Verified | unit tests, container build, real engine | `go vet` only, no run |
