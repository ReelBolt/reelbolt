---
title: Verify a download
sidebar_position: 7
description: Check that a ReelBolt Runner download is the file ReelBolt published, using the signed SHA-256 checksum list of the release.
---

# Verify a download

Each runner release on [GitHub](https://github.com/ReelBolt/reelbolt/releases) (tag `runner-vX.Y.Z`) has a `SHA256SUMS` file, and [reelbolt.ai/download](https://reelbolt.ai/download) shows the same checksums. Compare the checksum of your file with the one listed. If they differ, delete the file and download it again.

The list is signed with ReelBolt's release key (`SHA256SUMS.sig`). Check the signature first, so you know the list is ReelBolt's, then check your file against the list. The Windows files themselves are not code-signed.

Releases are also signed with cosign when the release job had that available: each file and `SHA256SUMS` has a `*.sigstore.json` bundle. If you use cosign, you can check the list against the repository's release workflow:

```sh
cosign verify-blob SHA256SUMS --bundle SHA256SUMS.sigstore.json \
  --certificate-identity "https://github.com/ReelBolt/reelbolt/.github/workflows/runner-release.yml@refs/tags/runner-vX.Y.Z" \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com
```

If a release has no bundle, use the `SHA256SUMS.sig` check above.

## Check the signature of the list

Download `SHA256SUMS` and `SHA256SUMS.sig` from the release, and `release-signing.pub` from the `cli` folder of the source repository. Then run:

```sh
ssh-keygen -Y verify -f release-signing.pub -I release@reelbolt.ai -n reelbolt-release \
  -s SHA256SUMS.sig < SHA256SUMS
```

It prints "Good signature" when the list is genuine. If it does not, delete the files and download them again.

## Windows (PowerShell)

```powershell
Get-FileHash .\reelbolt-runner-<version>-windows-amd64.msi -Algorithm SHA256
```

Use the exact file name you downloaded (`.msi` or `.zip`). Unsigned Windows releases have `-unsigned` in the file name, for example `reelbolt-runner-<version>-windows-amd64-unsigned.msi`.

## Linux

```sh
sha256sum reelbolt-runner_<version>_amd64.deb
sha256sum reelbolt-runner-<version>-linux-amd64.tar.gz
```

Or, with `SHA256SUMS` in the same folder, check every file you downloaded at once:

```sh
sha256sum -c --ignore-missing SHA256SUMS
```

The long hexadecimal value must match the listed one exactly.

## Windows signature

The Windows files are not code-signed, so the **Digital Signatures** tab in the file's properties is empty. See [Install on Windows](install-windows.md) for the SmartScreen warning.
