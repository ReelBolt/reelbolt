---
title: Install the command line
sidebar_position: 2
description: Install reelbolt on Linux, macOS or Windows with one line, pin a version, check the download, sign in, update and uninstall.
---

# Install the command line

## Install with one line

On Linux and macOS, run this in a terminal:

```sh
curl -fsSL https://reelbolt.ai/install.sh | sh
```

On Windows, run this in PowerShell:

```powershell
irm https://reelbolt.ai/install.ps1 | iex
```

The script installs the latest release of `reelbolt` for your computer (64-bit Intel or Arm on Linux and macOS, 64-bit Intel or AMD on Windows). It needs no administrator rights:

- Linux and macOS: `~/.local/bin/reelbolt`. If that folder is not on your `PATH`, the script tells you the line to add.
- Windows: `%LOCALAPPDATA%\Programs\reelbolt\reelbolt.exe`.

The files come from the public [ReelBolt releases on GitHub](https://github.com/ReelBolt/reelbolt/releases). Every release has a `SHA256SUMS` list signed with ReelBolt's release key (`SHA256SUMS.sig`). The script checks that signature, then the file's SHA-256 checksum, and installs nothing if either check fails. This needs `ssh-keygen`, which comes with Linux, macOS and Windows 10 or newer (the OpenSSH client).

### Read the script first

You can read what the script does before you run it. It is at [reelbolt.ai/install.sh](https://reelbolt.ai/install.sh) (and `install.ps1` next to it), and in the source repository. To run a copy you saved:

```sh
curl -fsSL https://reelbolt.ai/install.sh -o install.sh
less install.sh
sh install.sh
```

### Install a specific version

On Linux and macOS:

```sh
curl -fsSL https://reelbolt.ai/install.sh | sh -s -- --version 0.6.0
```

On Windows:

```powershell
$env:REELBOLT_VERSION='0.6.0'; irm https://reelbolt.ai/install.ps1 | iex
```

Replace `0.6.0` with the version you want. Each version is a release on the [releases page](https://github.com/ReelBolt/reelbolt/releases) with the tag `cli/vX.Y.Z`.

## Check it works

```sh
reelbolt --version
```

## Sign in

```sh
reelbolt auth login
```

This opens your browser so you can approve the sign-in. Other ways to sign in:

- `reelbolt auth login --device` prints a web address and a code. Use it on a computer without a browser, for example over SSH.
- `reelbolt auth login --api-key` asks for an [API key](../api/keys.md). Type or paste it when asked; it is not shown. Add `--token-stdin` to read one line from standard input. You can also set the `REELBOLT_API_KEY` variable, which takes priority.

Check who you are signed in as:

```sh
reelbolt auth status
```

`reelbolt auth logout` signs you out.

If you also run the local engine, a local target needs no sign-in: the engine's own token is the only credential. See [Run ReelBolt on your own machine](../local-engine.md).

## First commands to try

```sh
reelbolt --help
reelbolt projects --help
reelbolt doctor
```

`reelbolt doctor` checks that the program can reach ReelBolt and that the server offers the commands your tools rely on. See [Commands by topic](commands.md) for the rest.

## Check the download yourself

A checksum shows the file was not damaged on the way. The signature shows who published it: it was made with ReelBolt's release key, and the script has the matching public key built in.

### Verify the signature by hand

Download `SHA256SUMS` and `SHA256SUMS.sig` from the release page, and `release-signing.pub` from the `cli` folder of the source repository. Then run:

```sh
ssh-keygen -Y verify -f release-signing.pub -I release@reelbolt.ai -n reelbolt-release \
  -s SHA256SUMS.sig < SHA256SUMS
```

It prints "Good signature" when the list is genuine. Then check your file against the list: `sha256sum -c --ignore-missing SHA256SUMS` on Linux, `shasum -a 256 -c --ignore-missing SHA256SUMS` on macOS.

### If you cannot verify the signature

If a release has no valid signature, or `ssh-keygen` is missing, the script installs nothing. If you accept the risk and want the checksum check only, add `--insecure-skip-signature` (Linux and macOS) or, in PowerShell, set `$env:REELBOLT_INSECURE_SKIP_SIGNATURE='1'` before the install line.

## Other ways to install

- **Download by hand.** Open the [releases page](https://github.com/ReelBolt/reelbolt/releases), pick the release tagged `cli/vX.Y.Z`, download the file for your system (`reelbolt_<version>_linux_amd64.tar.gz`, `reelbolt_<version>_darwin_arm64.tar.gz`, `reelbolt_<version>_windows_amd64.zip` and so on) and `SHA256SUMS`, compare the checksum (and check the signature as shown above), then put `reelbolt` in a folder on your `PATH`. On Windows:

  ```powershell
  (Get-FileHash .\reelbolt_0.6.0_windows_amd64.zip -Algorithm SHA256).Hash
  ```

  The result must match the line for that file in `SHA256SUMS`. If it differs, delete the file and download it again.
- **Linux packages.** Each release has `.deb` and `.rpm` packages.
- **Go.** If you use Go: `go install github.com/ReelBolt/reelbolt/cli/cmd/reelbolt@v0.6.0`.

## Windows warning

The Windows program is **not code-signed**. The first time you run it, Windows may show "Windows protected your PC". That is expected for a program without a publisher signature, and it does not by itself mean something is wrong. The signature and checksum checks above are how you confirm the file is the one that was published.

## Update

Run the install line again. Without a version it installs the latest release over the old one. To go to a specific version, use the version form above.

## Uninstall

Delete the program file. Your sign-in stays in your computer's credential store until you remove it, so sign out first:

```sh
reelbolt auth logout
rm ~/.local/bin/reelbolt
```

On Windows:

```powershell
reelbolt auth logout
Remove-Item "$env:LOCALAPPDATA\Programs\reelbolt" -Recurse
```

If you added the folder to your `PATH` yourself, remove that entry too.
