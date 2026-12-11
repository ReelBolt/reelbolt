# Local editor window on Windows: popups and navigation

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

Keep D in place now. It is built and provable, and it needs no native code.

The corrected facts move the longer-term pick: C is now the preferred way to bring the editor
window to Windows (cheaper than first written, since the MIT COM wrappers can be copied), ahead of
A (private layout) and B (a carried fork). It is still native code that is only testable on
Windows, so it should be a separate ticket that ships only when the canary workflow passes against the new
host. The decision for the project owner is whether to fund
C now or to ship Windows without the editor window until then.

## Checking it on Windows

The workflow `local-editor-windows-navigation` is run by hand from the Actions tab. It builds
the desktop app for Windows with `CGO_ENABLED=0`, starts the editor window process with the
address of a local page on standard input, and serves two addresses:

- the page, which tries `window.open`, a top-level navigation, a foreign iframe and a server-side
  302 redirect, all to a second loopback origin (the canary), and
- the canary origin, which records every request it receives.

The check passes only if the canary received no request. A window host without the hooks fails it. While the editor window is refused on Windows the
workflow prints that and passes without checking anything; it becomes the real check once a host
that removes the refusal exists. The recorded requests and the
page's own log are uploaded as an artifact.
