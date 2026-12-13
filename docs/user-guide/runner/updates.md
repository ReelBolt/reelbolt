---
title: Updates
sidebar_position: 5
description: How the ReelBolt Runner updates itself, which installs you update by hand, and how to turn updates off or choose a channel.
---

# Updates

A Runner installed from the GitHub releases updates itself when it uses the Windows installer (.msi) or one of the Linux archives (.tar.gz). The .deb package and the Windows zip do not: you update them by hand. The Runner never needs to be paired again after an update.

Version 0.6.x and older do not update themselves. Install a newer version by hand once; from then on, the installs listed below update on their own.

## What updates itself

| Install | Updates itself | What happens |
| --- | --- | --- |
| Windows installer (.msi) | Yes | Installs silently once the app is idle, then starts the Runner again. |
| Windows zip | No | The Runner tells you that a new version exists. |
| Linux desktop archive (`reelbolt-runner-desktop_…tar.gz`) | Yes | Replaces the whole bundle, then the app restarts itself. |
| Linux command line archive (`reelbolt-runner-…tar.gz`) | Yes | Replaces the whole bundle, then stops. Your service manager starts it again. |
| .deb package | No | The Runner tells you that a new version exists. |

The Runner first checks shortly after it starts, then every six hours by default. It never interrupts a job. The desktop app also waits until no editor window is open and the local engine is idle. On Windows, the update also waits while any other Runner process from the same installation is busy.

## Keep a headless Runner running on Linux

After an update, `reelbolt-runner run` stops and does not start itself again. Run it under a service manager that restarts it, such as a systemd **user** unit with `Restart=always`. Save this as `~/.config/systemd/user/reelbolt-runner.service`, and change the paths if you extracted the archive somewhere else:

```ini
[Unit]
Description=ReelBolt Runner

[Service]
Environment=PATH=%h/.local/opt/reelbolt-runner:/usr/local/bin:/usr/bin:/bin
ExecStart=%h/.local/opt/reelbolt-runner/reelbolt-runner run
Restart=always

[Install]
WantedBy=default.target
```

Then enable it:

```sh
systemctl --user daemon-reload
systemctl --user enable --now reelbolt-runner
```

## What is checked

The new version comes from the GitHub releases. Before installing anything, the Runner checks that the list of files is signed by ReelBolt and that the SHA-256 of the download matches it. It never installs an older version over a newer one. A file that fails a check is discarded. The Windows installers are not code-signed.

## Choose a channel or turn updates off

- **In the desktop app:** in **Settings**, turn off **install updates automatically**, or turn on **Get early versions** for the `beta` channel.
- **In `runner.json`** (`%AppData%\ReelBolt` on Windows, `~/.config/ReelBolt` on Linux): set `"autoUpdate": false` to turn updates off, or `"updateChannel"` to `stable` (default) or `beta`.
- **For one run of the command line:** `reelbolt-runner run --no-auto-update`.

To see what is available and how your copy was installed:

```sh
reelbolt-runner update --check
```

## Update by hand

- **Windows:** quit the Runner, download the newer file from [reelbolt.ai/download](https://reelbolt.ai/download) or the [GitHub releases](https://github.com/ReelBolt/reelbolt/releases) (tag `runner/vX.Y.Z`), [check its checksum](verify-download.md) and install it. If Windows refuses to install over the old version, uninstall the old one first (see [Uninstall](uninstall.md)).
- **.deb:** download the newer package and run `sudo apt install ./reelbolt-runner_<version>_amd64.deb` again.
- **tar.gz:** download the newer archive and extract it over the old folder.

## If an update fails

The Runner keeps working. A failed check or download is retried later. If an install fails, the Runner tries that version up to three times, then waits for a newer release. If the Windows installer asks for a restart, restart your computer to finish the update. `reelbolt-runner update --check` tells you which of these happened.

## Go back to an older version

On a Linux archive install, restore the version that the last update replaced:

```sh
reelbolt-runner update --rollback
```

Otherwise, install the older file by hand. Windows refuses to install an older version over a newer one, so uninstall first. To stay on that version, turn updates off.

## Check your version

```sh
reelbolt-runner version
```
