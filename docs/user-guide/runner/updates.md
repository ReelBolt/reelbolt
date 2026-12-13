---
title: Updates
sidebar_position: 5
description: How to update the ReelBolt Runner. The builds on the GitHub releases do not update themselves, so you download and install each new version by hand.
---

# Updates

The Runner from the GitHub releases does not update itself, on Windows or on Linux. To update, download the newer version and install it over the old one. The Runner never needs to be paired again after an update.

The app's **install updates automatically** setting has no effect on these builds, because ReelBolt publishes no update channel for them.

## Update on Windows

1. Quit the Runner.
2. Download the newer Windows file from [reelbolt.ai/download](https://reelbolt.ai/download) or the [GitHub releases](https://github.com/ReelBolt/reelbolt/releases) (tag `runner/vX.Y.Z`), and [check its checksum](verify-download.md).
3. Install it. If Windows refuses to install over the old version, uninstall the old one first (see [Uninstall](uninstall.md)).

## Update on Linux

- **.deb:** download the newer package and run `sudo apt install ./reelbolt-runner_<version>_amd64.deb` again.
- **tar.gz:** download the newer archive and extract it over the old folder or into a new one.

## Check your version

```sh
reelbolt-runner version
```

This shows the version you run. Compare it with the newest version on the releases page.

## Go back to an older version

Install the older file the same way. Windows refuses to install an older version over a newer one, so uninstall first.
