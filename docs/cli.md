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
  with cosign keyless (`SHA256SUMS.sigstore.bundle`) and creates the GitHub release with the assets.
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
Releases are built and signed by the `cli-release.yml` workflow on the public repository, with no stored signing key.
The release carries `SHA256SUMS` (every asset) and `SHA256SUMS.sigstore.bundle`, a cosign keyless signature of
`SHA256SUMS` (GitHub OIDC, identity
`https://github.com/ReelBolt/reelbolt/.github/workflows/cli-release.yml@refs/tags/cli/vX.Y.Z`, issuer
`https://token.actions.githubusercontent.com`). The install scripts fail closed:

1. They require `cosign`: they download the bundle and run `cosign verify-blob` with that identity and issuer
   pinned for the version being installed. A missing `cosign`, a missing bundle or a signature that does not verify
   installs nothing and exits non-zero, with a message on how to install cosign.
2. They then check the SHA-256 of the archive against `SHA256SUMS`. This check is mandatory and fatal.
3. The only way around the signature check is the explicit `--insecure-skip-signature` (`-InsecureSkipSignature`, or
   `REELBOLT_INSECURE_SKIP_SIGNATURE=1`), which prints a warning that only the checksum was checked.

`REELBOLT_RELEASE_BASE` (a release directory or URL read instead of GitHub) is for tests and does not change the
pinned identity. `sh cli/test/install_test.sh` and `pwsh cli/test/install_ps1_test.ps1` run the installers against
fake release directories with a fake `cosign`.

## Releasing
Push a tag `cli/vX.Y.Z` on a commit that is on the default branch. `cli-release.yml` builds with GoReleaser,
checksums every asset, signs `SHA256SUMS` with cosign, verifies the signature, and creates the release (a pre-release
for a `0.x` version or a version with a suffix). Running the workflow by hand (`workflow_dispatch`) does the same
without publishing. See `docs/ci.md`, "Public releases".

Assets: `reelbolt_X_{linux,darwin}_{amd64,arm64}.tar.gz`, `reelbolt_X_windows_amd64.zip`, `.deb` and `.rpm` for
Linux, `SHA256SUMS`, `SHA256SUMS.sigstore.bundle`, `install.sh`, `install.ps1`. macOS builds are cross-compiled with
`CGO_ENABLED=0` and are not notarized.

## winget manifests

`cli/packaging/winget/` holds templates. `sh render.sh --version X.Y.Z --release-dir DIR` first verifies the checksum bundle with cosign (or refuses unless `--checksums-verified` is given), then fills version,
URL and SHA-256 from the release's `SHA256SUMS` into `out/<version>/`. The installer type is `zip` with a
nested `portable` installer, because the Windows asset is a zip.

## Not done

- Windows binaries are not Authenticode-signed; SmartScreen may warn.
- Nothing is submitted to `microsoft/winget-pkgs`; rendering is local only.
- No tag has been pushed and nothing has been published.
