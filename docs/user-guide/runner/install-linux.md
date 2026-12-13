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

The package installs the Runner under `/opt/reelbolt/runner`. Your package manager owns these files. The Runner does not update itself from a `.deb`: to update, download the newer `.deb` and run the same `apt install` command again.

## tar.gz archive

These steps install the command line Runner. The archive holds one top-level folder, so extract its contents into a folder you own:

```sh
mkdir -p ~/.local/opt/reelbolt-runner
tar -xzf reelbolt-runner-<version>-linux-amd64.tar.gz -C ~/.local/opt/reelbolt-runner --strip-components=1
export PATH="$HOME/.local/opt/reelbolt-runner:$PATH"
reelbolt-runner pair
reelbolt-runner run
```

The desktop app comes as `reelbolt-runner-desktop_<version>_linux-amd64.tar.gz`: extract it and run `start-desktop.sh` in its folder.

Both archives [update themselves](updates.md). The command line Runner stops after an update, so run it under a service manager that restarts it.

## Next

[Pair the Runner](pairing.md) with your workspace. If you want the Runner to start on its own, run it as a user service (for example a systemd **user** unit, so it can reach your keyring; see the [example unit](updates.md#keep-a-headless-runner-running-on-linux)). Verify the download first with [Verify a download](verify-download.md).
