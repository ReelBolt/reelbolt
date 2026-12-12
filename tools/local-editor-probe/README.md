# local-editor-probe

Developer tooling: a minimal Wails v3 (`v3.0.0-beta.28`) window that loads an editor URL, runs a
capability probe in the page (WebGL2, WebCodecs H.264 and AAC decoder configs, MediaSource, `<video>`
playback, VideoFrame upload to WebGL), plays the editor timeline, and writes `probe-result.json` and
screenshots to an output directory. The exit code is non-zero when a required capability is missing
(1), on timeout (2) or on setup failure (3).

This is its own Go module, like `runner/cmd/reelbolt-runner-desktop`, so the parent module does not
need a GUI toolchain.

## Build

Linux (Debian/Ubuntu): `sudo apt install build-essential pkg-config libgtk-4-dev libwebkitgtk-6.0-dev`,
then

```sh
cd tools/local-editor-probe
go build -o probe .
```

Windows (WebView2, no cgo):

```powershell
cd tools/local-editor-probe
$env:CGO_ENABLED = "0"
go build -o probe.exe .
```

## Run

Serve the static editor build and a stub, then point the probe at the editor page:

```sh
cd web && npm run build:local-editor
node scripts/local-contract-stub.mjs --ui .local-editor-out --port 18766
./probe -url 'http://127.0.0.1:18766/app/editor/local/?project=<id>&timeline=<id>' \
  -media-url 'http://127.0.0.1:18766/api/v1/projects/<id>/files/<file id>/content' -out probe-out
```

The contract stub serves the editor export under `/app/` and has no `/probe/clip.mp4`, so always pass `-media-url`.

`probe -h` lists the other flags (`-require`, `-timeout`, `-play`, `-shot-cmd`, `-width`, `-height`).
A screenshot needs a per-OS tool; pass one with `-shot-cmd`; it receives the target png path in the `PROBE_SHOT_OUT` environment variable (`$PROBE_SHOT_OUT` in sh, `%PROBE_SHOT_OUT%` in cmd).

On Linux in a container, mount the Wayland socket and set `WEBKIT_DISABLE_SANDBOX_THIS_IS_DANGEROUS=1`
(bubblewrap cannot create namespaces there). The manual Windows run is the `local-editor-windows-probe`
workflow.

## Running the Windows probe from GitHub

The workflow `local-editor-windows-probe` (`.github/workflows/local-editor-windows-probe.yml`) runs
this probe against the real WebView2 on a `windows-latest` runner. It only runs by hand:

1. In the repository's Actions tab, pick "local-editor-windows-probe" and choose "Run workflow"
   on the branch to test.
2. The job builds the local editor (`npm run build:local-editor`), builds `probe.exe` with
   `CGO_ENABLED=0`, starts the contract stub, waits until the editor page and the media URL answer,
   and runs the probe. Its exit code is the probe's: 0 when every required capability is present,
   1 when one is missing, 2 on timeout, 3 on setup failure (the stub did not serve the editor).
3. Download the artifact `local-editor-windows-probe` (kept 14 days): `probe-result.json`, any
   screenshots and `stub.log`.

Read `probe-result.json` for the capability list (WebGL2, WebCodecs H.264 and AAC decoder
configurations, MediaSource, `<video>` playback, VideoFrame upload to WebGL). A failed required
capability means the editor cannot run in the Windows window and the Windows package should not
offer it.
