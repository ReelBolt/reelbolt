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
| `reelbolt-engine`, the local engine | `engine/vX.Y.Z` | `reelbolt-engine_<version>_<rid>.tar.gz` (`linux-x64`, `linux-arm64` or `linux-musl-x64`) | [engine releases](https://github.com/ReelBolt/reelbolt/releases?q=engine%2Fv) |
| ReelBolt Runner, the desktop app | `runner/vX.Y.Z` | `.msi` or `.zip` on Windows, `.deb` or `.tar.gz` on Linux | [runner releases](https://github.com/ReelBolt/reelbolt/releases?q=runner%2Fv) |

The first public release ships the command line for macOS, Linux and Windows; the local engine for Linux only (`linux-x64`, `linux-arm64`, `linux-musl-x64`); and the desktop runner for Linux and Windows. The Windows runner is the compute runner only, and it is unsigned. There is no macOS runner or engine, and the local engine and the local editor are Linux first.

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
- **The local engine needs `ffmpeg` and `ffprobe` on your `PATH`.** It does not bundle them. Run `reelbolt-engine doctor` to check.
- **The Linux runner packages include the engine and the local editor.** The `.deb` and the desktop archive (`reelbolt-runner-desktop_<version>_linux-amd64.tar.gz`, started with `start-desktop.sh`) hold `reelbolt-engine` and the editor files, and set the settings below for you. The Windows package does not include them.
- **Otherwise the local editor** is a folder of files that the engine serves. The engine release does not contain it. It is the static export that `npm run build:local-editor` writes in the `web/` folder of the source repository (`web/.local-editor-out`).

## Start the engine and open the editor

Start the engine with a folder of your own as its root, and the editor folder as `--ui`:

```sh
reelbolt-engine serve --root ~/ReelBolt --ui <editor-folder>
```

The engine listens on `127.0.0.1` only and prints one line with its address. Open `http://127.0.0.1:PORT/app` from that line. Without `--ui` the engine serves no editor.

If you run the desktop runner on Linux, its tray menu has an **Open editor** row. One click starts the engine if it is not running, then opens the editor in a window of its own. It reads three settings, which the Linux packages set for you:

| Variable | Meaning |
| --- | --- |
| `REELBOLT_ENGINE_PATH` | The `reelbolt-engine` program. |
| `REELBOLT_EDITOR_UI_DIR` | The folder of the local editor. |
| `REELBOLT_ROOT` | Your ReelBolt folder. The default is `~/ReelBolt`. |

If a setting is missing, the tray row shows the name of the problem, such as `engine_path_missing`. The **Open editor** row is not offered on Windows. On Windows there is no local engine or local editor in this release.

The runner and the engine are separate programs. Pairing the runner with a workspace is a different step from starting the engine: see [Pair the Runner](runner/pairing.md).

## Where your files live

Your media stays in your project folders under the root, for example `~/ReelBolt/<project-name>/`. The engine never copies or changes it. It keeps its database, handshake and logs in `<root>/.reelbolt/`, and writes finished renders to a project's `renders/` folder. The full list is in [Where your files land](local-engine.md#where-your-files-land).

## What stays on your machine and what is sent

- **The local engine** keeps projects, footage analysis, timelines and renders on your disk. Nothing is sent to ReelBolt or to a model provider. It does not serve the assistant, agent workflows or transcripts: those answer `not_available_locally`.
- **A paired runner** takes the media steps of your hosted runs. Those steps run on your machine, and their results go back to the hosted service. AI model calls, transcription and billing stay on ReelBolt. Details: [Desktop runner](account/desktop-runner.md) and [Runner privacy](runner/privacy.md).

## Next

- [Run ReelBolt on your own machine](local-engine.md) for targets, the MCP server and limits.
- [Install the command line](cli/install.md).
- [ReelBolt Runner](runner/index.md).
