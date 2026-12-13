# Local editor window on Windows: popups and navigation

## Status

Option C is implemented. The workflow `local-editor-windows-navigation` has run it on a Windows runner;
the latest commit is re-checked by that workflow before each merge. The editor window process on Windows is now
a dedicated host in `runner/cmd/reelbolt-runner-desktop/internal/editorhost` (`native_windows.go`)
that drives WebView2 directly with `CGO_ENABLED=0`. It replaces the `editor_window_unsupported`
refusal, and the tray offers "Open editor" on Windows only when the WebView2 runtime is installed
(`editorhost.HostAvailable`). Linux and macOS are unchanged.

Proven here, on Linux, by unit tests: the standard-input address contract, fail-closed
registration at every settings and handler step, `ui.NavigationAllowed` on every event kind
(top-level, frame, new window) through a fake surface, the GOOS gate for the tray row and the
refusal, and the private user-data folder path. `GOOS=windows CGO_ENABLED=0 go vet ./...` and a
`windows/amd64` build of the desktop module pass.

Unproven until the workflow `local-editor-windows-navigation` passes on a Windows runner: that the
COM handlers are called and honoured by a real WebView2, that every popup, navigation, redirect,
iframe, link and form attempt is blocked before a request leaves, that the page still renders, and
that the host's own first navigation arrives with `Sec-Fetch-Site: none`. The user-data folder's
owner-only ACL and the WebView2 loader path are likewise unexercised.

The COM wrappers are a trimmed copy of the MIT-licensed `internal/webview2` tree of Wails
`v3.0.0-beta.28` (see `THIRD_PARTY_NOTICES.md`). The copy is patched where the generated code is
wrong for the calls the host makes: string getters pass a nil pointer instead of its address, the
controller creation call passes the window handle by address, and the settings interface lookups
were issued on the webview instead of the settings object. Only the calls the host uses were
audited.

## Goal

The editor window shows the engine's own pages from a loopback address and nothing else. On
Windows the window must:

1. deny every popup (WebView2 `NewWindowRequested`), and
2. cancel any navigation to another origin before the request leaves the machine
   (WebView2 `NavigationStarting`, whose arguments carry the target URI and can be cancelled).

If neither can be done, the Windows package ships without the editor window. The allow decision
itself is `ui.NavigationAllowed(engineOrigin, target)`, which is plain Go and unit-tested on any
machine. What is missing on Windows is only the native wiring that asks it.

The editor window already runs as its own process, started by the tray app with the launch
address on standard input. It registers no Wails services and serves no assets of its own, so it
does not have to be a Wails window.

## What is verified

Read in the module sources of `v3.0.0-beta.28` (pinned) and `v3.1.0` (latest tagged release at
the time of writing); both behave the same here.

- The Windows window keeps its WebView2 controller in a private field of an unexported type.
  `WebviewWindow.NativeWindow()` returns the top-level window handle (an `HWND`), not a WebView2
  object.
- The only navigation hook is `NavigationStartingCallback func(sender *ICoreWebView2)`: it gets the
  webview and no event arguments, so it can neither read the target nor cancel. Wails' own
  handler only resets hit-test regions. Wails registers no `NewWindowRequested` handler, and the
  only navigation event in its Windows event list is `WebViewNavigationCompleted`.
- Wails does ship the building blocks, under `internal/webview2/pkg/webview2` (MIT, generated COM
  wrappers, about 1.4 MB and 313 files, plus a 28 KB `combridge` package and a 52 KB loader).
  They include `NewICoreWebView2NavigationStartingEventHandler` and
  `NewICoreWebView2NewWindowRequestedEventHandler`, the event arguments with `GetUri`,
  `PutCancel` and `PutHandled`, the frame-level navigation handler, and the settings interfaces
  for web messages and developer tools. They are in `internal/`, so no other module can import
  them.
- `github.com/jchv/go-webview2` (MIT, February 2026 pseudo-version) declares the
  `AddNavigationStarting` and `AddNewWindowRequested` slots but has no handler objects for them
  and no callback in its `Chromium` type.
- `go list -m -versions` shows `v3.0.0`, `v3.1.0` and nightly `v3.2.0` builds after the pinned
  beta. Nightlies after `v3.1.0` were not inspected.

## Requirements for any native window host

Whatever hosts the editor window on Windows must:

1. check every `NavigationStarting`, redirects included, against `ui.NavigationAllowed`, and
   cancel the navigation before the request goes out;
2. also cancel `FrameNavigationStarting`, so a foreign iframe cannot load;
3. handle `NewWindowRequested` with `PutHandled(true)` and open no window;
4. fail closed: if any handler cannot be registered, the window does not show a page;
5. disable host objects, web messages and developer tools.

## Options

### A. Reach the controller behind the Wails window

Read the private controller through `unsafe` and reflection, then register handlers on it.

- The handler objects exist now, but they are internal, so this option still has to bring its own
  copy of them (the same copy as C) and also depend on the private field layout of one Wails
  version. That layout dependence is what makes it the worst of the native options: a wrong guess
  is memory corruption, and it breaks silently on any Wails bump.
- Cost: the copy plus the unsafe access. Risk: high. Licence: MIT, notice carried.
- Test without Windows: the allow decision only.

### B. A patch carried against Wails, or a newer release

- `v3.1.0` does not expose the hooks. A newer nightly was not inspected.
- With the handler objects already in Wails, a patch is small: pass the event arguments to the
  navigation callback and register a `NewWindowRequested` handler that honours a window option.
  The cost is carrying a fork (or a `replace`) of a large dependency and rebasing it on each
  bump, for the sake of one window. It is also a change that upstream might accept.
- Cost: low to write, standing maintenance cost. Risk: medium. Licence: MIT.
- Test without Windows: the allow decision only; the patch needs the Windows workflow.

### C. A dedicated Windows-only window host for the editor window process

A small host using the WebView2 loader directly, with the same standard-input address contract,
no services, and the requirements above, with no cgo (`CGO_ENABLED=0` keeps working, as the
loader and COM go through `syscall`).

- With the MIT wrappers in Wails to copy from, the COM part is no longer written from scratch:
  copy the `webview2`, `combridge` and loader packages (or only the subset the host needs) into
  the desktop module with their licence notice. What is left to write is the window class and
  message loop, environment and controller creation, and the handlers' bodies, which are short.
  This makes C materially cheaper than first estimated, but it is still native code that cannot
  run here and carries a copied generated tree of about 1.5 MB (less if trimmed).
- Risk: medium. A mistake shows up as a crash or as a window that does not block; the canary
  workflow below is what turns that into a visible failure. One window becomes a hand-written
  host while the tray stays on Wails.
- Test without Windows: the stdin contract and the decision wiring behind an interface, on
  Linux. The native part is checked by the workflow below.

### D. Leave the editor window out of the Windows package

- Cost: none. Risk: none to security; Windows users get no editor window meanwhile.
- Done: the tray omits "Open editor" on Windows and the window process refuses `-editor-window`
  with `editor_window_unsupported`. Both are covered by Linux tests for both systems.

## Recommendation

Option C, chosen by the project owner. D stays as the fallback: with no WebView2 runtime the tray
omits "Open editor" and the window process refuses `-editor-window` with
`editor_window_unsupported`.

## What the host does

- Created window with no page; the WebView2 controller stays hidden until every step below has
  succeeded.
- Settings disabled: host objects, web messages, developer tools, default context menus, status
  bar, general autofill, password autosave and browser accelerator keys (the keys that open
  developer tools or new windows). A setting the runtime does not offer is a failure.
- Handlers registered: `NavigationStarting` and `FrameNavigationStarting` cancel any target for
  which `ui.NavigationAllowed(engineOrigin, uri)` is false (redirects arrive as further
  `NavigationStarting` events); `NewWindowRequested` sets `Handled` and opens nothing.
- Network layer, in depth: event cancels act after the browser has decided to navigate, so the
  host also denies the request itself.
  - `add_WebResourceRequested` with the filter `*` for every resource context: a request whose
    address is not the engine origin (same host and port; `data:`, `blob:` of the engine origin
    and `ws:` to the engine host are allowed) gets a 403 response created by the host and never
    leaves WebView2. A response that cannot be created or set is a failure (`editor_window_event_failed`).
  - Browser arguments for the environment: `--proxy-server=http://127.0.0.1:1` with
    `--proxy-bypass-list=<-loopback>;<engine host:port>`. Chromium evaluates bypass rules with the
    last match winning, and `<-loopback>` removes the implicit bypass of loopback addresses, so
    only the engine host and port connect directly; every other address, including other loopback
    ports, goes to a closed local proxy port and fails to connect. `--dns-prefetch-disable`,
    `--no-pings` and a list of prefetch and preconnect features are turned off.
  - Both are part of the lockdown steps: if the handler or the filter cannot be registered, the
    window never shows a page.
  - Not chosen: a host-resolver rule (it does not apply to an IP address) and an environment
    variable override (the loader ignores them on purpose).
- WebRTC: UDP and STUN do not pass through the request filter or the proxy setting by default,
  so the environment also gets `--force-webrtc-ip-handling-policy=disable_non_proxied_udp`,
  `--webrtc-ip-handling-policy=disable_non_proxied_udp` and `--enforce-webrtc-ip-permission-check`.
  With the proxy being a closed port, no UDP route exists. This relies on Chromium honouring those
  switches in WebView2 and is checked only by the argument test, not on a runtime.
- Permissions and downloads: for a microphone request whose
  requesting address passes `ui.NavigationAllowed` for the engine origin (the voiceover recorder),
  `PermissionRequested` leaves the state at its default, so WebView2 asks the user; the host never
  sets "allow". Every other kind and origin (camera, geolocation, notifications, clipboard,
  sensors) is denied.
  `DownloadStarting` (on `ICoreWebView2_4`) reads the download address from the download operation
  and lets the download continue only if it is on the engine origin or is a `blob:` of the engine
  origin (film and output downloads); every other download, including `data:`, is cancelled and
  an unreadable address is cancelled. Both are lockdown steps: a runtime without `ICoreWebView2_4`,
  or a failed registration, stops the window before it shows a page. The Linux and macOS windows
  keep the platform default behaviour for these prompts.
- Worker requests: the filter is registered for the default request source kinds, which do not
  include service and shared workers. Those are covered by the proxy layer only.
- After startup the host does not rely on posting a close message: if a cancel, a handled flag, a
  deny state or a block response cannot be set, or an event arrives without arguments, the process
  prints `editor_window_event_failed` and exits at once, so no request is let through while the
  window waits to close.
- Fail closed: if any setting or handler cannot be applied, or a cancel cannot be set, the window
  never shows a page and the process exits with `editor_window_lockdown_failed: <step>` (or
  `editor_window_event_failed` after startup). A startup that does not complete in 60 seconds
  exits with `editor_window_webview2_failed`.
- The first navigation is `webview.Navigate(<address from standard input>)` from the host, a
  browser-initiated top-level navigation.
- The WebView2 user-data folder is `%LocalAppData%\ReelBolt\editor-webview2`, created with a
  protected ACL that grants only the current user; the loader ignores the user-data and
  browser-argument environment overrides.
- Only the engine origin: the allow decision is the origin of the address read from standard
  input.

## Checking it on Windows

The workflow `local-editor-windows-navigation` builds the desktop app for Windows with
`CGO_ENABLED=0`, starts the editor window process with the address of a local page on standard
input, and serves two addresses: the page, and the canary, a second loopback origin that records
every request it receives. It runs by hand (`workflow_dispatch`) and, in the public repository, on
pull requests that touch `runner/**`.

The page, once loaded, tries `window.open` (with and without `noopener`), a foreign iframe, a link
click, a link click with `target=_blank`, a form post, a form post with `target=_blank`, a
top-level navigation and a server 302 redirect, all to the canary. Before the run, the workflow
requests the canary itself to prove it records requests, then clears it.

The check passes only if all of these hold (besides the host and server evidence listed below,
the window log must show every handler registered, a cancel for a foreign frame navigation, a
foreign top-level navigation and a foreign redirect, a handled popup, and a blocked foreign
sub-resource request, so a zero-hit canary is not accepted as proof on its own):

- the canary received zero requests (its log carries a timestamp, the `Sec-Fetch-*` headers and the
  user agent of each hit, and the window log a millisecond timestamp `at=` per line, so a hit can
  be placed against the host's cancel events);
- the page loaded, rendered (a frame callback ran and the heading had layout), loaded a
  same-origin iframe, ran every attempt, and was still the current page at the end (the positive
  control: a host that blocks everything fails it);
- the first request to `/app/bootstrap` carried `Sec-Fetch-Site: none`;
- the window process printed no `editor_window_` error and was still running at the end.

The window's output, the page log, the bootstrap request headers and the canary log are uploaded as
the artifact `local-editor-windows-navigation`.

The capability probe in `tools/local-editor-probe` is a separate manual check
(`local-editor-windows-probe`, see its README).

## Windows arm64

The editor window is refused on Windows arm64 with the code `WINDOWS_ARM64_UNSUPPORTED`
(`editorhost.Run` exits 2 with that code, `HostAvailable` reports false so the tray does not
offer "Open editor", and `RunNative` returns the same error). The host has only been built and
checked for amd64.
