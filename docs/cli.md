# The `reelbolt` command line: releases and packaging

Developer note. The design is in [`design/reelbolt-cli.md`](design/reelbolt-cli.md) (section 5); the user
pages are under [`user-guide/cli/`](user-guide/cli/index.md).

## How a release is built

- The module lives in `cli/`, so a release is a tag named `cli/v<version>`. For Go, the module path
  `github.com/ReelBolt/reelbolt/cli` with tag `cli/v0.6.0` is version `v0.6.0`, so
  `go install github.com/ReelBolt/reelbolt/cli/cmd/reelbolt@v0.6.0` resolves to that tag. The form
  `@cli/v0.6.0` is a revision query, not a version, and yields a pseudo-version.
- `.github/workflows/cli-release.yml` (its "tag is on master" check also accepts `main`, the public repository's default branch) runs only on a pushed `cli/v*` tag, or by hand as a snapshot dry
  run that publishes nothing.
- The `build` job has read-only permissions. It runs GoReleaser (`cli/.goreleaser.yaml`) with publishing
  and signing skipped, and uploads `dist/` as a workflow artifact.
- The `release` job is the only one with `contents: write` and `id-token: write`. It signs `SHA256SUMS`
  with cosign keyless (`SHA256SUMS.sigstore.json`) and creates the GitHub release with the assets.
- Archives: `reelbolt_<version>_<os>_<arch>.tar.gz` (Linux and macOS, amd64 and arm64) and `.zip` (Windows amd64),
  plus `.deb` and `.rpm` from nfpm. Builds use `-trimpath` and stamp
  `internal/version.Version`.
- `.github/workflows/cli-ci.yml` runs vet, gofmt, tests, a cross-build, the generator diff checks (when
  `cli/tools/genindex` or `cli/tools/genverbs` exist) and the install script test.

## Before the first release

Do not push a `cli/v*` tag until both of these are configured in the repository settings:

1. Environment: Settings, Environments, New environment `cli-release`. Turn on Required reviewers and add
   the maintainers who may approve a release. The `release` job declares this environment, so it pauses
   for approval before it signs or publishes anything.
2. Tag ruleset: Settings, Rules, Rulesets, New tag ruleset. Target the pattern `cli/v*`, set enforcement
   to Active, restrict creations (and updates and deletions) to the maintainers, and add no bypass for
   anyone else.

The `release` job also refuses to run unless the tagged commit is reachable from `master`, runs
`sha256sum -c SHA256SUMS` over every asset, and only then signs and publishes. `install.sh` is copied into
the assets and listed in `SHA256SUMS`, so the signature covers it. The Go toolchain is pinned by the
`toolchain` line in `cli/go.mod`, and the release build does not use the module cache.

The release identity is hard-coded to the repository `ReelBolt/reelbolt` and the workflow file
`cli-release.yml`, in `install.sh`, `render.sh` and the user pages; a fork must change them. The build also
requires a `LICENSE` file (AGPL-3.0-only) at the repository root and fails without it. The workflow
creates a local `v<version>` tag with `git tag -f` (never pushed; it overwrites a same-named product tag on the runner only, and `GORELEASER_CURRENT_TAG` points GoReleaser at it) because GoReleaser validates against a semver tag; the
dry run has no version input and uses GoReleaser's snapshot version.

## Install scripts
`cli/install.sh` (Linux and macOS, amd64 and arm64) and `cli/install.ps1` (Windows PowerShell 5.1 and 7, amd64)
install from the public GitHub releases of `ReelBolt/reelbolt`. They are served byte-identical from
`https://reelbolt.ai/install.sh` and `https://reelbolt.ai/install.ps1` and attached to each release;
`sh cli/test/install_drift_test.sh` fails when the site copies differ.

- `curl -fsSL https://reelbolt.ai/install.sh | sh` installs the latest CLI release (the first `cli/v*` tag in
  `https://api.github.com/repos/ReelBolt/reelbolt/releases?per_page=100`). `sh -s -- --version X.Y.Z` pins,
  `--install-dir DIR` or `REELBOLT_INSTALL_DIR` sets the directory (default `$HOME/.local/bin`). No sudo.
- `irm https://reelbolt.ai/install.ps1 | iex` does the same on Windows; options come from the parameters
  `-Version`, `-InstallDir` or from `REELBOLT_VERSION` and `REELBOLT_INSTALL_DIR`. It installs to
  `%LOCALAPPDATA%\Programs\reelbolt` and adds that directory to the user PATH once; open a new terminal after.
- Downloads use https only (TLS 1.2 or later). Nothing is installed until every check has passed.

## How a release is verified
Locally published releases are signed with an SSH ed25519 key, not with cosign. The release carries
`SHA256SUMS` and `SHA256SUMS.sig`. The scripts fail closed:

1. They embed the pinned public key (`cli/release-signing.pub`, one `allowed_signers` line, principal
   `release@reelbolt.ai`, namespace `reelbolt-release`) and run
   `ssh-keygen -Y verify -f allowed_signers -I release@reelbolt.ai -n reelbolt-release -s SHA256SUMS.sig < SHA256SUMS`
   before trusting any line of `SHA256SUMS`. `ssh-keygen` ships with macOS, Linux and the Windows 10 OpenSSH client.
2. They then check the SHA-256 of the archive against `SHA256SUMS`. This check is mandatory and fatal.
3. A missing `SHA256SUMS.sig`, a signature that does not verify, a missing `ssh-keygen` or any download error
   installs nothing and exits non-zero. While `cli/release-signing.pub` still holds the placeholder, the
   installers refuse with "this build of the installer has no signing key".
4. The only way around the signature is the explicit opt-out `--insecure-skip-signature` (`-InsecureSkipSignature`,
   or `REELBOLT_INSECURE_SKIP_SIGNATURE=1`), which prints a warning that only the checksum was checked.

The tests replace the pinned key with `REELBOLT_TEST_ALLOWED_SIGNERS`, honoured only when
`REELBOLT_RELEASE_BASE` is a local directory. `sh cli/test/install_test.sh` and `pwsh cli/test/install_ps1_test.ps1`
run against fake release directories with throwaway keys.

The Actions-built release (`cli-release.yml`) is separate: it signs `SHA256SUMS` with cosign keyless
(`SHA256SUMS.sigstore.json`, identity
`https://github.com/ReelBolt/reelbolt/.github/workflows/cli-release.yml@refs/tags/cli/vX.Y.Z`, issuer
`https://token.actions.githubusercontent.com`). The install scripts do not use it; verify it by hand with
`cosign verify-blob` if you want that trail.

## Local release path
GitHub Actions on the private repository can be unavailable, so a release can be built and published by hand.

1. Put the real public key into `cli/release-signing.pub` and into the constant at the top of both install scripts
   (same line), then run `sh cli/scripts/check-release-key.sh`; it fails while the placeholder is present.
2. Run `sh cli/scripts/release-local.sh --version X.Y.Z --signing-key PATH_TO_PRIVATE_KEY --out DIR`.
   The key must live outside the repository and is never printed or copied. The script runs GoReleaser v2.20.4
   (installed, or the `goreleaser/goreleaser:v2.20.4` Docker image) with publishing and signing skipped, copies
   `install.sh` and `install.ps1` into `DIR` and into `SHA256SUMS`, signs `SHA256SUMS` into `SHA256SUMS.sig`,
   verifies that signature against `cli/release-signing.pub`, runs `sha256sum -c`, and lists the files.
   `--unsigned-dry-run` builds without signing for a test; never publish its output.
3. The repository root has no `LICENSE` (the public repository adds it). The script copies one in for the build only when
   it is missing, from `--license PATH` or from the public repository, and removes it again; GoReleaser reads it from
   `cli/LICENSE`, which a build hook copies and git ignores.
4. Publish the files in `DIR` as a pre-release tagged `cli/vX.Y.Z` on `ReelBolt/reelbolt` with the GitHub CLI.

Assets: `reelbolt_X_{linux,darwin}_{amd64,arm64}.tar.gz`, `reelbolt_X_windows_amd64.zip`, `.deb` and `.rpm` for
Linux, `SHA256SUMS`, `SHA256SUMS.sig`, `install.sh`, `install.ps1`. macOS builds are cross-compiled with
`CGO_ENABLED=0` and are not notarized.

## winget manifests

`cli/packaging/winget/` holds templates. `sh render.sh --version X.Y.Z --release-dir DIR` first verifies the checksum bundle with cosign (or refuses unless `--checksums-verified` is given), then fills version,
URL and SHA-256 from the release's `SHA256SUMS` into `out/<version>/`. The installer type is `zip` with a
nested `portable` installer, because the Windows asset is a zip.

## Not done

- Windows binaries are not Authenticode-signed; SmartScreen may warn.
- Nothing is submitted to `microsoft/winget-pkgs`; rendering is local only.
- No tag has been pushed and nothing has been published.
