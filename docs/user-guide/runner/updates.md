---
title: Updates
sidebar_position: 5
description: How to update the ReelBolt Runner. A Windows build made as an unsigned release updates itself from a signed manifest; on other builds you download and install the new version.
---

# Updates

A Windows runner built as an unsigned release can update itself (see below). On Linux, and on any build without that option, download the newer version and install it over the old one. The Runner never needs to be paired again after an update.

## Update on Windows

A Runner built as an unsigned Windows release can fetch updates itself. It still accepts only files listed in a manifest signed with ReelBolt's release key whose SHA-256 matches; it skips only Windows' publisher-signature check, because the files have none. `reelbolt-runner version` shows `authenticode: skipped (unsigned release build)` on such a build. To update by hand instead, follow the steps below.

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

This shows the version you run. These builds do not check for updates, so compare it with the newest version on the releases page.

## Go back to an older version

Install the older file the same way. Windows refuses to install an older version over a newer one, so uninstall first.
