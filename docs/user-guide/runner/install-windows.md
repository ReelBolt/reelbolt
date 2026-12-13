---
title: Install on Windows
sidebar_position: 2
description: Install the ReelBolt Runner on Windows 10 or 11, and what to expect from the Windows SmartScreen warning.
---

# Install on Windows

1. Download the Windows file (named `reelbolt-runner-<version>-windows-amd64`, ending in `.msi` or `.zip`) from [reelbolt.ai/download](https://reelbolt.ai/download) or from the [ReelBolt releases on GitHub](https://github.com/ReelBolt/reelbolt/releases) (releases tagged `runner/vX.Y.Z`).
2. Optional but recommended: [check the download](verify-download.md).
3. Open the file and follow the prompts. The Runner installs for your user only, in `%LOCALAPPDATA%\ReelBolt\Runner`. It does not ask for administrator rights and does not install a background service.
4. Start **ReelBolt Runner** from the Start menu, then [pair it](pairing.md).

The Windows package is the compute runner only. It takes the media work of your hosted runs; it does not include the local engine or the local editor, which are Linux first.

## The SmartScreen warning

The Windows files are **not code-signed** in this release. Windows SmartScreen warns about programs that have no publisher signature, so you will probably see **"Windows protected your PC"**. That is expected for these builds and does not by itself mean something is wrong.

The files are named with `-unsigned` so this is visible before you open them. Because there is no signature to check, the [checksum](verify-download.md) is how you confirm the file is the one ReelBolt published. Compare it before you install.

If the checksum matches and you want to go on:

1. Click **More info**. The publisher shows as unknown.
2. Click **Run anyway**.

If the checksum does not match, delete the file and do not install it.

## Update

The Windows download is the compute runner only. There is no local engine on Windows in this release, so there is nothing else to update.

The unsigned Windows release can fetch updates itself: it accepts only files listed in a manifest signed with ReelBolt's release key whose SHA-256 matches. To update by hand instead, download the newer file and install it over the old one. See [Updates](updates.md).
