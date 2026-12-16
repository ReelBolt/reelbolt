---
title: Run the local engine, the runner and the local editor
sidebar_position: 12.6
description: Download the local engine and the desktop runner from the public releases, check them, start the engine, open the local editor and know what stays on your machine.
---

# Run the local engine, the runner and the local editor

This page is the short path to working on your own computer: download the files, check them, start the local engine, open the local editor and know what stays local. [Run ReelBolt on your own machine](local-engine.md) has the full reference.

## What you download

Every file is on the public [ReelBolt releases on GitHub](https://github.com/ReelBolt/reelbolt/releases). Each program has its own tag family, so there is no single "latest" release. Open the filtered list for the program you want and take the newest entry.

| Program | Tag | Files | List |
| --- | --- | --- | --- |
| `reelbolt`, the command line | `cli/vX.Y.Z` | `reelbolt_<version>_<os>_<arch>.tar.gz` (`.zip` on Windows) | [cli releases](https://github.com/ReelBolt/reelbolt/releases?q=cli%2Fv) |
| `reelbolt-engine`, the local engine | `engine/vX.Y.Z` | `reelbolt-engine_<version>_<rid>.tar.gz` (`linux-x64`, `linux-arm64` or `linux-musl-x64`), or `reelbolt-engine_<version>_win-x64.zip` | [engine releases](https://github.com/ReelBolt/reelbolt/releases?q=engine%2Fv) |
| ReelBolt Runner, the desktop app | `runner/vX.Y.Z` | `.msi` or `.zip` on Windows, `.deb` or `.tar.gz` on Linux | [runner releases](https://github.com/ReelBolt/reelbolt/releases?q=runner%2Fv) |

The first public release ships the command line for macOS, Linux and Windows; the local engine for Linux (`linux-x64`, `linux-arm64`, `linux-musl-x64`) and Windows x64 (`win-x64`); and the desktop runner for Linux and Windows x64. The Windows runner package also holds the local engine and the local editor. The Windows downloads are unsigned. There is no macOS runner or engine.

The `engine/v*` and `runner/v*` releases do not exist until they are published, so those lists are empty until then. The existing `cli/v0.6.0` and `runner-v0.6.0` releases carry only the older signature and no cosign bundle, so the installers cannot verify them. Install the next version (for example `cli/v0.6.1`); until it exists, the installers cannot verify a download.

## Check what you downloaded

Each release has a `SHA256SUMS` list and its signature, `SHA256SUMS.sigstore.bundle`, made by ReelBolt's public build. Download all three into one folder, then check the list and your files:

Replace `X.Y.Z` with the version number of the release you downloaded.

```sh
IDENTITY_CLI='https://github.com/ReelBolt/reelbolt/.github/workflows/cli-release.yml@refs/tags/cli/vX.Y.Z'
IDENTITY_ENGINE='https://github.com/ReelBolt/reelbolt/.github/workflows/engine-release.yml@refs/tags/engine/vX.Y.Z'
IDENTITY_RUNNER='https://github.com/ReelBolt/reelbolt/.github/workflows/runner-github-release.yml@refs/tags/runner/vX.Y.Z'
cosign verify-blob \
  --bundle SHA256SUMS.sigstore.bundle \
  --certificate-identity "$IDENTITY_CLI" \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com \
  --certificate-github-workflow-repository ReelBolt/reelbolt \
  --certificate-github-workflow-trigger push \
  SHA256SUMS
sha256sum -c --ignore-missing SHA256SUMS
```

Use `$IDENTITY_CLI` for the command line, `$IDENTITY_ENGINE` for the engine and `$IDENTITY_RUNNER` for the runner in the `cosign` command.

The first command prints `Verified OK` when the list came from ReelBolt's build. The second prints `OK` for every file you downloaded. `cosign` is a free program from [Sigstore](https://docs.sigstore.dev/cosign/system_config/installation/). If a check fails, delete the files and download them again.

The Windows programs are **not code-signed**, so Windows SmartScreen shows "Windows protected your PC" when you run one. That is expected. The checks above are how you confirm the file is the one ReelBolt published. See [Install on Windows](runner/install-windows.md).

## What you need on the machine

- **The runner bundle includes `ffmpeg` and `ffprobe`.** They sit next to the runner program and are the versions ReelBolt releases with.
- **Video renders in the runner need Docker (24 or newer) or Podman (5 or newer).** The runner does not bundle one. Without it the runner still takes the lighter media work and tells ReelBolt that it cannot render.
- **The local engine needs `ffmpeg` and `ffprobe` on your `PATH`.** The engine download does not bundle them. Run `reelbolt-engine doctor` to check.
- **The runner packages include the engine and the local editor.** On Linux, the `.deb` and the desktop archive (`reelbolt-runner-desktop_<version>_linux-amd64.tar.gz`, started with `start-desktop.sh`) set the settings below for you. On Windows x64, the `.msi` and `.zip` put `reelbolt-engine.exe` and the `editor-ui` folder beside the runner, where it finds them.
- **Otherwise the local editor** is a folder of files that the engine serves. The engine release does not contain it. It is the static export that `npm run build:local-editor` writes in the `web/` folder of the source repository (`web/.local-editor-out`).

## Start the engine and open the editor

Start the engine with a folder of your own as its root, and the editor folder as `--ui`:

```sh
reelbolt-engine serve --root ~/ReelBolt --ui <editor-folder>
```

The engine listens on `127.0.0.1` only and prints one line with its address. Open `http://127.0.0.1:PORT/app` from that line. Without `--ui` the engine serves no editor.

If you run the desktop runner on Linux or Windows x64, its tray menu has an **Open editor** row, and the app window has an **Open editor** button at the top of its sidebar. Both do the same thing. One click starts the engine if it is not running, then opens the editor in a window of its own. It reads three settings. The Linux packages set them for you, and on Windows the runner finds the engine and the editor beside itself:

| Variable | Meaning |
| --- | --- |
| `REELBOLT_ENGINE_PATH` | The `reelbolt-engine` program. |
| `REELBOLT_EDITOR_UI_DIR` | The folder of the local editor. |
| `REELBOLT_ROOT` | Your ReelBolt folder. The default is `~/ReelBolt`. |

If a setting is missing, the tray row shows the name of the problem, such as `engine_path_missing`. On Windows, the **Open editor** row appears only when the Microsoft Edge WebView2 runtime is installed. The window button is always there: when the editor cannot open, it is greyed out or shows the reason under it.

The runner and the engine are separate programs. Pairing the runner with a workspace is a different step from starting the engine: see [Pair the Runner](runner/pairing.md).

## Windows

- **x64 only.** Windows on Arm is not supported, and no Arm package is built. A program that starts the engine through its protocol gets `ENGINE_PLATFORM_NOT_SUPPORTED`. When the runner cannot open the editor window, it reports `editor_window_unsupported`.
- **One package.** Install the [Windows runner](runner/install-windows.md). It holds the runner, the engine, the editor, `ffmpeg.exe` and `ffprobe.exe`. To run the engine without the runner, download `reelbolt-engine_<version>_win-x64.zip` from the engine releases. That zip does not include `ffmpeg.exe` or `ffprobe.exe`, so put both on your `PATH`.
- **Unsigned.** Windows SmartScreen shows **"Windows protected your PC"** with an unknown publisher. [Check the download](#check-what-you-downloaded), then click **More info** and **Run anyway**.
- **The editor window uses WebView2.** The editor asks you before it uses the microphone, and downloads from the editor work. Other addresses are blocked, and no popup opens.
- <a id="windows-fonts"></a>**Fonts.** On Windows, the engine reads DejaVu Sans from the `fonts` folder beside `reelbolt-engine.exe`. Keep that folder with the program. A render that has titles or captions and cannot find the font is refused with `FONT_NOT_AVAILABLE`.
- **Keep folders private.** Use scratch and output folders that only your account can change, never a shared folder. A program that passes `ffmpeg` and `ffprobe` paths to the engine must name `.exe` files in a folder that other ordinary users cannot modify.
- **Performance is not verified.** Graphics performance and timeline playback have not been tested on real GPU hardware.

## How the editor prepares your footage

When a video is on the timeline, the engine makes a lighter copy of it for playback: a small H.264 preview video, plus the waveform and the filmstrip of the timeline. It makes one at a time, at low priority, with the same `ffmpeg` it renders with. While a copy is being made the viewer says "Preparing preview"; it never says so for ever. Every file ends in one of three states:

- **Ready.** The viewer plays the lighter copy. The copy is reused the next time you open the project, also after the engine restarts, and is made again only when the file changes. A file you delete or replace has its copies removed.
- **Not needed.** A still image or a sound-only file has no picture to prepare, a video without sound has no waveform, and a very short clip has no filmstrip. The editor says so and plays the original.
- **Failed.** The viewer says "Preview failed" and names the reason, for example `DERIVATIVE_TOOL_FAILED` when `ffmpeg` cannot read the file, or `DERIVATIVE_TIMEOUT` when making the copy took longer than the engine allows. Use **Try again** in the viewer's list to make the copy again.

## Where your files live

Your media stays in your project folders under the root, for example `~/ReelBolt/<project-name>/`. The engine never copies or changes it. It keeps its database, handshake, logs and lighter copies in `<root>/.reelbolt/`, and writes finished renders to a project's `renders/` folder. The full list is in [Where your files land](local-engine.md#where-your-files-land).

## What stays on your machine and what is sent

- **The local engine** keeps projects, footage analysis, timelines and renders on your disk. Nothing is sent to ReelBolt, and nothing is sent to a model provider unless you add your own transcription key and allow it for a project (see [Transcribe with your own key](#transcribe-with-your-own-key)). It does not serve the assistant or agent workflows: those answer `not_available_locally`.
- **A paired runner** takes the media steps of your hosted runs. Those steps run on your machine, and their results go back to the hosted service. AI model calls and billing stay on ReelBolt. Details: [Desktop runner](account/desktop-runner.md) and [Runner privacy](runner/privacy.md).

## Transcribe with your own key {#transcribe-with-your-own-key}

The Analyse tab can transcribe speech in the local editor with a transcription provider you choose and pay yourself.

1. **Add the key.** In the ReelBolt app, open **Settings > AI keys** and add the key for your transcription provider. Until a key is added, the transcribe button is off and the Analyse tab says: "Add a transcription key in the ReelBolt app: Settings > AI keys."
2. **Allow it for the project.** The first time you transcribe in a project, the editor asks you to confirm. You tick the box and choose **Allow and transcribe**. The choice covers the audio of that project's videos and is saved for that project only. Cancelling sends nothing. To withdraw it, use **Stop allowing transcription for this project** in the Analyse tab.
3. **Read the result.** The words appear in the Transcript and Subtitles tools like any other transcript.

What leaves your PC: only the audio of the video you transcribe, sent to your provider's address, which the confirmation shows. Your key is kept in your computer's credential store (for example Windows Credential Manager) and never in files, and the editor never shows it. Nothing is sent to ReelBolt.

What it costs: no ReelBolt credits. You pay your provider directly, at their price, for the audio length.

If you run the engine yourself, it reads `REELBOLT_TRANSCRIPTION_ENDPOINT` (the provider's base address, `https` unless it is on your own machine), `REELBOLT_TRANSCRIPTION_MODEL` (default `whisper-1`) and `REELBOLT_TRANSCRIPTION_API_KEY` when it starts.

## Voice-overs, generated clips and pictures {#voice-overs-and-generated-clips}

The Media pool has a **Create** menu with **Voice-over**, **Generate clip** and **Image**. Each one runs either with your own key or on ReelBolt cloud, whichever you chose for it in the ReelBolt app under **Settings > Voice and video**. Signing in to ReelBolt for cloud is under **Settings > This computer**. An entry that cannot run is greyed out and says why.

1. **Describe it.** Type the text for the voice, describe the clip and pick its length, resolution and shape, or describe the picture and pick its shape.
2. **Allow it for the project.** Before the first estimate, the editor names where your request goes: your provider's address, or ReelBolt cloud. You tick the box and choose **Allow**. The choice is saved for that project and that feature only.
3. **See the estimate and accept it.** Nothing is started before you do. With your own key the estimate is an approximate charge from your provider, in dollars, and no ReelBolt credits are used. On ReelBolt cloud it is a number of credits, with your balance. If you set a limit for one action in **Settings > Voice and video**, an estimate above it is refused.
4. **Wait for it.** The dialog shows progress and a **Stop** button. When it finishes, the audio, the video or the picture is in your Media pool like any other file.

Refusals are named and say what to do:

- `ai_not_configured`: add a key in the ReelBolt app (Settings > Voice and video).
- `ai_not_signed_in`: sign in to ReelBolt in the ReelBolt app (Settings > This computer) to use ReelBolt cloud.
- `ai_consent_required`: allow it for this project first.
- `ai_spend_cap_exceeded`: the estimate is above your limit for one action.
- `INSUFFICIENT_CREDITS`: buy credits in the ReelBolt dashboard.
- `PLAN_NOT_ENTITLED`: your plan does not include this; change plans in the ReelBolt dashboard.
- `ai_image_source_too_large` and `ai_image_source_invalid`: the picture you chose to edit is too large, or is not a PNG, JPEG or WebP picture (a WebP picture is converted on your PC to JPEG, or to PNG if it has transparency, before it is sent).
- `ai_price_unavailable`: with your own key, only models with a known price can run, so the spending limit can be checked; choose a priced model or use ReelBolt cloud.
- `CONTENT_BLOCKED`: the description was blocked by the content rules; change it.

Pictures that come from a workflow step result cannot be edited this way. To change a picture you already have, open the menu on its tile in the Media pool and choose **Edit with AI**, describe the change, and follow the same steps. Each time you open it, you must also tick **This picture will be sent to** the address shown, even if you allowed generating before; The price is shown only after you tick it, and nothing is sent before then; Start stays off until you do. The result is a new picture in the project's `AI/` folder; your original is not changed. On ReelBolt cloud the picture to edit can be at most 2.95 MB.

What leaves your PC: the text or the description you typed and, when you use **Edit with AI**, the picture you chose, sent to the address the confirmation shows. Your key stays in your computer's credential store and the editor never shows it.

## Next

- [Run ReelBolt on your own machine](local-engine.md) for targets, the MCP server and limits.
- [Install the command line](cli/install.md).
- [ReelBolt Runner](runner/index.md).
