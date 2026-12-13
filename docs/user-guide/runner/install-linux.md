---
title: Install on Linux
sidebar_position: 3
description: Install the ReelBolt Runner on Linux from a .deb package or a tar.gz archive, downloaded from the public GitHub releases.
---

# Install on Linux

Download one format from [reelbolt.ai/download](https://reelbolt.ai/download) or from the [ReelBolt releases on GitHub](https://github.com/ReelBolt/reelbolt/releases) (releases tagged `runner/vX.Y.Z`; the release also lists a `SHA256SUMS` file, see [Verify a download](verify-download.md)). Replace `<version>` below with the version in the file name you downloaded.

## .deb (Ubuntu 24.04 or newer, and equivalent Debian releases)

The package needs GTK 4 and WebKitGTK 6.0 (`libgtk-4-1`, `libwebkitgtk-6.0-4`), which Ubuntu 22.04 does not provide. On an older system use the archive instead.

```sh
sudo apt install ./reelbolt-runner_<version>_amd64.deb
reelbolt-runner pair
```

The package installs the Runner under `/opt/reelbolt/runner`. Your package manager owns these files. The Runner does not update itself: to update, download the newer `.deb` and run the same `apt install` command again.

## tar.gz archive

The archive has no top-level folder, so extract it into a folder you own:

```sh
mkdir -p ~/.local/opt/reelbolt-runner
tar -xzf reelbolt-runner-<version>-linux-amd64.tar.gz -C ~/.local/opt/reelbolt-runner
~/.local/opt/reelbolt-runner/opt/reelbolt/runner/reelbolt-runner pair
~/.local/opt/reelbolt-runner/opt/reelbolt/runner/reelbolt-runner run
```

The program is `opt/reelbolt/runner/reelbolt-runner` inside that folder. Run it from there, or add that folder to your `PATH` if you want to run `reelbolt-runner` from anywhere.

This build does not update itself. To update, download the newer archive and extract it over the same folder.

## Next

[Pair the Runner](pairing.md) with your workspace. If you want the Runner to start on its own, run it as a user service (for example a systemd **user** unit, so it can reach your keyring). Verify the download first with [Verify a download](verify-download.md).
