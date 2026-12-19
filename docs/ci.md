# Continuous Integration

CI builds and tests everything on GitHub-hosted runners; a push to `master` also publishes
signed images to GHCR. There is no self-hosted runner pool: every job runs on a runner GitHub
provides (free, with unlimited minutes, for a public repository), so a pull request from a
fork never executes on infrastructure we own.

| Workflow | File | Trigger |
|----------|------|---------|
| CI | [`.github/workflows/ci.yml`](../.github/workflows/ci.yml) | push to `master`, every PR, manual |
| CodeQL | [`.github/workflows/codeql.yml`](../.github/workflows/codeql.yml) | push to `master`, every PR, weekly, manual. C#, Go, JavaScript/TypeScript |
| Secret scan | [`.github/workflows/secret-scan.yml`](../.github/workflows/secret-scan.yml) | push to `master`, every PR, manual. gitleaks over the full history. On a PR the config and ignore file come from the base commit: the tree's `.gitleaksignore`/`.gitleaks.toml` are overwritten with the base copy (or deleted) before the scan, so a PR cannot suppress its own finding. `.github/scripts/secret-scan-trust-test.sh` proves it (plants a fake secret plus a self-serving ignore/allowlist; the scan must still exit 1) and runs as the `trust-test` job |
| Blue-green deploy | `.github/workflows/blue-green-deploy.yml` | manual dispatch only, on `master` in the upstream repository, and only while the repository variable `BLUE_GREEN_DEPLOY_ENABLED` is `true`; the deploy job waits for approval of the `production` environment. Setup in an operator document |
| CLA | [`.github/workflows/cla.yml`](../.github/workflows/cla.yml) | pull requests (contributor license agreement check) |
| Image release | [`.github/workflows/image-release.yml`](../.github/workflows/image-release.yml) | `v<VERSION>` tag (for example `v0.8.0`). Publishes the container images; waits for approval of the `release` environment. Maintainers only; inert in forks. See "Releasing images" below |
| Runtime image release | [`.github/workflows/runtime-image-release.yml`](../.github/workflows/runtime-image-release.yml) | `runtime-v*` tag (the desktop runner's sandbox runtime image). Maintainers only; inert in forks |
| Runner release | [`.github/workflows/runner-release.yml`](../.github/workflows/runner-release.yml) | `runner-v*` tag (publishes the desktop runner to the `beta` channel), manual dispatch (a new version, a no-rebuild `promote` of a published beta to `stable`, or a build-and-verify dry run). Maintainers only; inert in forks. Linux only: every job runs on `vars.RUNNER_RELEASE_LABEL`, else `vars.CI_RUNNER_LINUX`, else `ubuntu-24.04` with the toolchains in pinned containers (Windows is cross-built and signed on Linux). Build jobs use no environment and no secret; only the Windows signing job (when publishing) and `publish` use `release`; a dry run uses the secret-free `release-dry-run`. See [`runner/build/README.md`](../runner/build/README.md) |

Maintainers also operate a private deployment workflow that is not part of this repository's
public layout. It is guarded to the upstream repository, so it never runs in a fork. The
blue-green deploy workflow in the table is separate, and is off until enabled.

## Runner model

**Self-hosted notes for `runner-release.yml`.** The workflow needs `docker` on the runner and
nothing else: no `sudo`, no `apt`, no hosted-only tools (the guests in
`.github/self-hosted` have docker, the runner user is in
the `docker` group, and there is no sudo). The Linux toolchain runs in a digest-pinned
`ubuntu:24.04` container (`runner/build/ci`), the Windows one in `runner/build/windows`.
Repository variables: `RUNNER_RELEASE_LABEL` routes the release jobs (register the pool, or a
subset, with a dedicated label that `ci.yml` never references; that is hygiene, not a boundary,
since a PR workflow can name any label, and the ephemeral per-job VM is the isolation), falling
back to `CI_RUNNER_LINUX`; `RUNNER_ARM64_RUNNER` (a runner label) adds a linux-arm64 leg, absent
means none. The Windows signing job needs only curl (OIDC exchange in
`runner/build/windows/azure-oidc-token.sh`), no `az` CLI. There is no shared cache (per-run
tmpfs). Nothing schedules the workflow: if the machine is off, jobs queue until a runner
appears. The workflow has not yet run on GitHub Actions.

- All jobs: `ubuntu-latest` (4 vCPU, 16 GB RAM, about 14 GB free SSD), plus `ubuntu-24.04-arm`
  for the native arm64 smoke render and `windows-latest` for the runner's Windows tests.
- Pull requests use the read-only `GITHUB_TOKEN` and no secrets. `pull_request_target` is not
  used anywhere. Workflows start with `permissions: contents: read`; a job widens its own
  token only where it must (`docker-publish`: `packages: write`, `id-token: write`; CodeQL:
  `security-events: write`).
- Third-party actions are pinned to a full commit SHA with the version in a trailing comment.
  Dependabot (`github-actions` ecosystem, weekly) proposes the bumps.
- Pull requests cancel their own superseded runs; `master` runs are never cancelled, so the
  publish and signing of a commit always finishes.
- The composite action [`.github/actions/free-disk-space`](../.github/actions/free-disk-space/action.yml)
  deletes unused preinstalled toolchains (Android SDK, GHC, CodeQL bundles, ...) at the start of
  the Docker, .NET and compose end-to-end jobs.
- GPU and model-backed work (speech, video and image generation, transcription models) is not
  part of CI and cannot run on hosted runners. Such checks are manual and run on your own
  hardware; a workflow for them would be `workflow_dispatch` only.

## Resource budget

| Job | What it needs on the 16 GB / 14 GB runner |
|-----|--------------------------------------------|
| `docker` / `docker-publish` (12 images, one VM per matrix leg) | 3-5 GB of layers per leg; each leg is a fresh VM and starts with the free-disk step. `sandbox-runtime` also builds `linux/arm64` under QEMU (slowest leg) |
| `dotnet` | the .NET SDK, restore cache and test binaries; low |
| `runner-e2e` | builds the `sandbox-runtime` image locally and runs a throwaway Postgres plus the Go gateway/worker; about 6 GB RAM, 8 GB disk |
| `editor-e2e` | the isolated compose stack (`e2e/scripts/editor-v2-stack.sh`, built from source) plus Chromium. Budget about 8-10 GB RAM and 8-10 GB disk; Playwright runs at most 2 workers (`EDITOR_E2E_WORKERS`). This is a budget, not a measurement: confirm it with the first hosted run and, if the job is OOM-killed or runs out of disk, change it to `workflow_dispatch` only rather than raising the limits |
| `nginx-live`, `infra-lint`, `node`, `go`, `golangci-lint`, `docs-site` | light |

Estimated GitHub-hosted time for a full run (everything triggered, as on a push to `master`):
about 100-140 job-minutes of which roughly 20-30 minutes wall-clock, because the jobs run in
parallel. Pull requests run only the jobs whose paths changed (see "Path filtering"), typically
5-30 job-minutes. These are estimates scaled from earlier runs on a smaller machine; there is
no hosted measurement yet.

## What runs

| Job | Covers | Checks |
|-----|--------|--------|
| `go` (matrix: `api`, `sandbox`, `runner`) | the three Go modules | `go mod tidy` is a no-op, `gofmt`, `go vet`, `go build ./...`, `go test ./... -race` + coverage artifact |
| `runner-windows` | `runner/` | `go vet` and `go test -race` on `windows-latest` (runtime detection is OS-specific). The `go` job's `runner` leg also cross-compiles for `windows/amd64` and `linux/arm64`. |
| `golangci-lint` (matrix: `api`, `sandbox`, `runner`) | the three Go modules | golangci-lint v2.13.2, config in [`.golangci.yml`](../.golangci.yml) |
| `dotnet` | `inference/ReelBolt.sln` (Shared, Inference.Api, WorkflowEngine, WorkflowEngine.Tests) | `dotnet restore`/`build -c Release` (Roslyn + .NET analyzers run here), `dotnet test` with TRX + Cobertura coverage artifacts |
| `dotnet-format` | same solution | `dotnet format --verify-no-changes --severity warn` — blocking, and one of the jobs the `ci` aggregate requires |
| `node` (matrix: `web`, `site`) | both Next.js apps | `npm ci`, `tsc --noEmit`, `npm run lint` (ESLint), `npm test` (Vitest, `web` only), `npm run build` |
| `docs-site` | `docs/` + `docs-site/` | `npm ci`, `npm run build` (Docusaurus over `docs/user-guide` only — fails on any broken link, so it doubles as the user-guide link check; its `postbuild` step, `scripts/assert-user-guide-only.mjs`, fails when the output has a `developer` route or a page from outside the user guide — see [`docs-site.md`](docs-site.md)); it builds every language, then runs `npm run i18n:test` and the non-strict `npm run i18n:stale` (a warning listing stale and untranslated pages) |
| `docker` (matrix: 12 images, incl. `mcp`) | every Dockerfile | buildx build with a GHA layer cache per image, `contents: read` only, never pushes. On a push to `master` in the upstream repository, **and only while the repository variable `PUBLISH_IMAGES` is `true`** (unset by default: nothing is pushed to GHCR until a maintainer sets it, because the images contain GPL ffmpeg and need a source offer first), the sibling job `docker-publish` runs instead: same matrix, and it pushes `ghcr.io/reelbolt/reelbolt-<name>:<sha>` and `:master` with an SBOM and provenance attestation and signs the digest with cosign (keyless, GitHub OIDC). Only `docker-publish` holds `packages: write`/`id-token: write`, so no pull request job can mint the OIDC token the maintainers' deploy workflow verifies. Builds `web`/`site`/`docs-site` at their `production` target and `sandbox` at `sandbox-runtime`, `control-plane`, `runner-gateway` and `worker` (the D13 CloudPool worker, whose image is the only CI-built one that runs customer renders); `inference-api` gets the whole `/docs` tree through a named `build-contexts` entry (`platform-docs=./docs`, for the assistant's documentation search) and `docs-site` only the user guide and its translations (`docs=./docs/user-guide`, `docs_i18n=./docs/user-guide-i18n`; the developer docs are not published). |
| `sandbox-runtime-arm64` | `sandbox/**`, Dockerfiles | Native `ubuntu-24.04-arm` runner: builds `sandbox-runtime` for `linux/arm64` and smoke-renders one second at 320x180 through the stable headless-shell path. The `docker` job's `sandbox-runtime` entry also builds `linux/amd64,linux/arm64` (arm64 under QEMU). |
| `infra-lint` | the plumbing | `infra/scripts/check-secrets.sh` literal-secret tripwire ([`secrets.md`](secrets.md)), actionlint (+ shellcheck on `run:` blocks), ShellCheck on `*.sh`, hadolint on all eight Dockerfiles, `docker compose config` schema check, and static wiring checks under `infra/scripts/tests/` (among them `funnel-env-wiring.test.sh`: the new-user funnel switches and `SITE_FORWARD_TOKEN` reach every service that reads them, nginx included; and `cloudflare-rules.test.sh`: the shape and limits of `infra/cloudflare/rate-limit.*.rules.json`). A change to `.env.example` alone also runs this job |
| `editor-e2e` | `e2e/tests/editor-v2/**` against an isolated local stack, in 4 Playwright shards (`E2E · editor v2 (N/4)`, each builds its own stack, artifacts `editor-e2e-html-report-N` and `editor-e2e-diagnostics-N`; 75 min each, 150 with the WebKit dispatch input) | Runs on every push and manual dispatch, and on a PR only when the editor, its API/render code or the suite changed (paths filter `editor-e2e`). Installs ffmpeg/ffprobe from the pinned static build (`infra/scripts/install-ffmpeg.sh`, no sudo) and Playwright chromium with `--with-deps` starts the stack with `e2e/scripts/editor-v2-stack.sh up` (compose project `reelbolt-editor-remediation`, loopback ports, no LLM or paid provider), then runs `e2e/scripts/editor-v2-picture-storage.sh apply` so presigned storage URLs name a host the runner can reach (the picture upload specs need it), runs `npm run test:editor-v2` on the `desktop` and `pixel7` projects (`iphone14webkit` too when the `editor_webkit` dispatch input is set), uploads the HTML report without traces, then `down -v` and deletes `/tmp/editor-remediation`. Rows that cannot pass yet are listed in `e2e/tests/editor-v2/expected-failures.ts`. Advisory: not in the `ci` aggregate's `needs`, see "Editor E2E is advisory" below |
| `stripe-catalog-sync` | `tools/stripe-catalog-sync/**`, `e2e/stripe-mock/**`, `inference/src/ReelBolt.Inference.Api/Billing/plans.catalog.json` | `node --test` in the dependency-free Stripe catalog sync tool, then `node --test e2e/stripe-mock/server.test.mjs` for the e2e Stripe fake (no `npm ci`, no network beyond loopback, no Stripe call). The tool tests cover the promotion-target SQL and the founder window. Path filter `stripe-catalog`: on a PR it runs only when the tool, the fake or the plan catalog they read changed; skipped otherwise, which the `ci` aggregate accepts. See [`tools/stripe-catalog-sync/README.md`](../tools/stripe-catalog-sync/README.md) |
| `ci` | — | Aggregate gate. Point branch protection at this single check rather than the matrix legs |

## No pipe into an early-exiting reader

Under `pipefail`, `a | grep -q x` can fail although `x` matched: the reader exits at the first match, `a` gets SIGPIPE
and the pipeline reports its status. ShellCheck reports only some forms (SC2337), so `infra-lint` runs
`infra/scripts/tests/no-pipe-into-quiet-reader.test.sh`. It fails on a pipe into `grep`/`egrep`/`fgrep`/`zgrep` with
`-q`, `-l`, `-L`, `-m` or their long forms, `head`, `sed` with `q` or `awk` with `exit`, across line breaks, in every
shell script that ships in the public tree (with or without `pipefail`) and in every exported workflow `run:` block
run by `bash` or with no `shell:` (actionlint lints those with `pipefail`). Run it locally with `bash infra/scripts/tests/no-pipe-into-quiet-reader.test.sh` (needs `python3`).

Write instead: `grep -q x <<<"$value"` (bash), capture the output first, `grep x >/dev/null` (reads all input, works
in `sh`), or `sed -n '1p'` in place of `head -n 1`. A `head`, `sed` or `awk` pipeline followed by `|| true` is allowed.

## Releasing images

The `Image release` workflow publishes the container images for a release. It is separate from the `docker-publish` job of `ci.yml`, which pushes the per-commit `:<sha>` images from the default branch.

1. Make sure the release commit is on the default branch and the repo-root `VERSION` file holds the version to release.
2. Tag that commit `v<VERSION>` and push the tag, for example `git tag v0.8.0 && git push origin v0.8.0`.
3. The `verify` job fails the run unless the tag equals `v` plus the contents of `VERSION`, and unless the tagged commit is an ancestor of the default branch.
4. The `publish` jobs wait for a maintainer to approve the `release` environment (so does `release-assets`; `verify` needs no approval). After approval, each image goes through the GPL publication gate and source bundle, is pushed with an SBOM and provenance attestation, and is signed with cosign (keyless, GitHub OIDC). The GPL source bundles are kept as workflow artifacts for 90 days. When every image is published, the `release-assets` job attaches all source bundles (`.tar.gz` and `.sha256`) to the GitHub Release for the tag, creating it as a draft first if it does not exist; review and publish the draft yourself. A tag with a hyphen (for example `v0.8.0-rc1`) creates the draft as a pre-release and never as the latest release. New GHCR packages start private: after the first release, set each `reelbolt-*` package to public in the organisation's package settings and link it to the repository.

Every image is pushed as `ghcr.io/reelbolt/reelbolt-<name>:<version>` (the tag without the leading `v`) and `:<sha>`. No `:latest` tag is pushed: the project is in alpha, so pin the version or the digest.

Verify a signature (the identity is the `image-release.yml` workflow at the tag):

```sh
cosign verify \
  --certificate-identity-regexp '^https://github\.com/ReelBolt/reelbolt/\.github/workflows/image-release\.yml@refs/tags/v' \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com \
  ghcr.io/reelbolt/reelbolt-go-api:0.8.0
```

`infra/scripts/tests/image-release-matrix.test.sh` (part of `infra-lint`) fails when the image list or the publish steps of `image-release.yml` drift from `ci.yml`, so change both together.

## Public releases

Three workflows publish to the GitHub Releases of `ReelBolt/reelbolt`. The command line and engine need no secret beyond `GITHUB_TOKEN` (the runner also needs its update signing keys, below); integrity is `SHA256SUMS` plus a cosign keyless signature of it (`SHA256SUMS.sigstore.bundle`, GitHub OIDC).

| Tag | Workflow | Assets |
|---|---|---|
| `cli/vX.Y.Z` | `cli-release.yml` | the CLI archives, `.deb`, `.rpm`, `install.sh`, `install.ps1` |
| `engine/vX.Y.Z` | `engine-release.yml` | `reelbolt-engine_<version>_<rid>.tar.gz` for linux-x64, linux-arm64, linux-musl-x64, plus `reelbolt-engine_<version>_win-x64.zip` (unsigned; it is published only after the `verify-windows` job runs version, doctor, serve and mcp smoke checks on `windows-latest`); no macOS engine |
| `runner/vX.Y.Z` | `runner-github-release.yml` | Linux amd64 desktop `.deb` and `.tar.gz` (with the engine and the editor UI), the daemon `.tar.gz`, the ffmpeg source tarballs, the unsigned Windows `.msi` and `.zip` (with the engine, its fonts and licence, and the editor UI) |

The `runner-v*` workflow (`runner-release.yml`, R2 and the signed update manifest) is separate and unchanged.

**Runner self-update.** `runner-github-release.yml` stamps its builds with the GitHub release download root and the update public keys, and publishes a signed update manifest to the rolling pre-releases `runner-update-stable` and `runner-update-beta` (a version with a `-` suffix goes to beta only, any other version to both). The feed never moves to an older version than a published manifest whose signature verifies; a manifest that does not verify is replaced. Which installs replace themselves is in [`runner/internal/update/README.md`](../runner/internal/update/README.md), "Updating from GitHub releases".

| Name | Kind | Required on a tag push |
| --- | --- | --- |
| `RUNNER_RELEASE_PUBLIC_KEY_CURRENT` | repository variable | yes |
| `RUNNER_RELEASE_PUBLIC_KEY_NEXT` | repository variable | no |
| `RUNNER_MANIFEST_SIGNING_KEY` | secret of the environment `runner-release-github` | yes |
| `RUNNER_RELEASE_PUBLIC_KEY_MLDSA` | repository variable | only together with the ML-DSA secret |
| `RUNNER_MANIFEST_MLDSA_SIGNING_KEY` | secret of the environment `runner-release-github` | only together with the ML-DSA variable |

Create the keys with `reelbolt-manifest gen-key` and `gen-mldsa-key`. A tag push fails early when a required name is missing. The `sign` job assembles the manifests over the published assets, signs them and verifies them with the public keys before anything is published.

A `workflow_dispatch` dry run needs no secrets: it signs with throwaway keys. Dry runs and tag pushes both run the Linux update end to end (`runner/build/update-e2e.sh`), and, with two test MSIs signed with a throwaway certificate, the Windows update end to end (`runner/build/windows/update-e2e.ps1`) on `windows-latest`. `publish` runs only when both end-to-end jobs pass.

Each workflow has the same jobs. The build jobs produce the assets with `contents: read`; `sign` is the only job with `id-token: write`: it refuses a tag whose commit is not reachable from `master` or `main`, writes `SHA256SUMS` over every asset, runs `cosign sign-blob --bundle`, then `cosign verify-blob` with the workflow identity regexp for the repository; `publish` has `contents: write`, creates the release with the GitHub CLI and `--verify-tag`, and marks it a pre-release for a `0.x` version or a version with a suffix. `publish` runs only on a tag push in `ReelBolt/reelbolt`. Running a workflow with `workflow_dispatch` (version input for the engine and runner) builds, signs and verifies without publishing; the signing identity in that run names the branch, and the verification uses it.

Environments. The `sign` and `publish` jobs run in the environment `cli-release`, `engine-release` or `runner-release-github` on a tag push; a `workflow_dispatch` dry run uses `release-dry-run` (no reviewers, no secrets), so it needs no approval. The owner must create the three release environments with required reviewers, restrict them to the tag patterns `cli/v*`, `engine/v*` and `runner/v*`, and add tag rulesets for the same patterns so only maintainers can create them. Only `runner-release-github` holds secrets, the runner update signing keys above.

Signing identities. `infra/release-identities.txt` lists, per product, the workflow file and tag prefix. `release-tools.sh verify` pins `^https://github\.com/ReelBolt/reelbolt/\.github/workflows/<workflow>@refs/tags/<tag>$` (the tag must be the prefix plus a dotted version; a dry run pins its branch ref), the issuer `https://token.actions.githubusercontent.com`, the repository, and the trigger (`push` for a tag, `workflow_dispatch` for a dry run). `install.sh` and `install.ps1` pin the CLI identity the same way. `public-release.test.sh` fails when an installer, script, docs page or site string names a workflow and tag prefix that disagrees with that file.

The shared steps live in `infra/scripts/release-tools.sh` (`sums`, `sign`, `verify`, `default-branch`, `notes`). The `default-branch` gate takes the repository's real default branch from `DEFAULT_BRANCH` (set from `github.event.repository.default_branch`), fails when it is empty, and accepts only a tagged commit reachable from `origin/$DEFAULT_BRANCH`. Each sign job first refuses a manual run on a tag and a push whose ref is not a tag of its own family. The release notes state that the Windows binaries are unsigned (SmartScreen warns), what each release ships (the command line: macOS, Linux and Windows; the engine: linux-x64, linux-arm64, linux-musl-x64 and an unsigned win-x64 zip, no macOS; the runner: Linux and Windows x64, the Windows package being unsigned and holding the local engine and editor, with no macOS runner or engine), and how to verify with `sha256sum -c` and `cosign verify-blob`.

The runner finds the engine and the editor beside its own program, or through `REELBOLT_ENGINE_PATH` and `REELBOLT_EDITOR_UI_DIR`. `infra/scripts/assemble-runner-linux.sh` adds `reelbolt-engine` and the exported editor (`web/.local-editor-out`) to the runner `.deb`, replaces the `reelbolt-runner-desktop` wrapper by one that sets both variables, and writes the desktop `.tar.gz` (start it with `start-desktop.sh`). `infra/scripts/verify-runner-linux-artifact.sh <tar.gz|.deb|dir>` asserts an artifact holds the desktop binary, the editor UI and the engine; the workflow runs it on both desktop packages. The Windows package holds `reelbolt-engine.exe`, `fonts/` (the fonts and their licences), `ENGINE_LICENSE.txt` and `editor-ui/` beside the runner: `runner/build/windows/stage-engine.sh` stages them and `verify-package.sh` checks the result.

`engine-release.yml` also runs `infra/scripts/check-engine-version.sh`: the published linux-x64 engine's `version` output must equal the version being released.

Self-tests: `infra/scripts/tests/public-release.test.sh` (in `infra-lint`, fake `cosign`; like `publish-engine.test.sh` it needs `bash`, not `sh`) and the installer tests under `cli/test` (in `cli-ci.yml`).

### First release checklist

1. Create the environments `cli-release`, `engine-release`, `runner-release-github` (required reviewers) and `release-dry-run` (no reviewers); add tag rulesets for `cli/v*`, `engine/v*`, `runner/v*`.
2. Make sure the release commit is on the default branch and `LICENSE` is at the repository root.
3. Run each workflow once with `workflow_dispatch` (dry run): it must end green with a verified signature and nothing published.
4. Tag in this order, waiting for each release to appear: `cli/vX.Y.Z`, then `engine/vX.Y.Z`, then `runner/vX.Y.Z` (the runner packages bundle an engine built from the same commit).
5. Verify each release: download `SHA256SUMS` and `SHA256SUMS.sigstore.bundle`, run `cosign verify-blob` as printed in the release notes, then `sha256sum -c --ignore-missing SHA256SUMS`.
6. The CLI, engine and runner releases exist from 0.7.0 (0.7.2 was the latest before 0.8.0). The older `cli/v0.6.0` and `runner-v0.6.0` releases carry only the old signature and are never re-signed: each new version must be a new tag (for example `cli/v0.8.0`, `engine/v0.8.0`, `runner/v0.8.0`).
7. Do not publish the older `runner-release.yml` outputs, including the AppImage, for this release. That workflow stays the R2 and signed-manifest path and is not used here.

## Path filtering

The `changes` job (`dorny/paths-filter`) decides which stacks a **pull request**
touched, so a copy tweak under `/site` does not rebuild eight container images.
Push events to `master` ignore the filter and run everything.

A filter also lists files **outside** its own folder when that stack's tests read them. The `api`
filter names four Inference API sources that Go drift tests read and compare with their Go copies:
`inference/src/ReelBolt.Shared/Acquisition/**` and `Services/Telemetry/AttributionSanitizer.cs`
(`api/services/acquisition_vocabulary_drift_test.go`), `Marketing/marketing-consent.wording.json`
(`api/services/marketing_consent_test.go`) and `ReelBolt.Shared/Data/Models/RunnerEnums.cs`
(`api/models/runner_enum_drift_test.go`). Without them a pull request that changed only the C# side
passed with the Go test never run, and `master` turned red after the merge. A new cross-stack drift
test needs its source file added to the reading stack's filter.

`paths-filter` lists the PR's files through the GitHub API, so the `changes`
job carries its own `permissions: { contents: read, pull-requests: read }` on
top of the workflow-wide `contents: read`. That is enough for Dependabot PRs
too: their runs get a read-only `GITHUB_TOKEN` scoped to the permissions the
workflow declares, and a read of the PR's file list is all the job needs.

## Dependabot pull requests

Dependabot PRs run the same workflow as everyone else's and are judged by the
same `ci` check. Two things are worth knowing when one is red:

- **Every job skipped, `Detect changed stacks` failed in under two seconds with
  no steps** — the runner never started. Until October 2026 the repo's
  Dependabot PRs (#138–#154) all failed exactly like this, and the job's
  annotation said why: `The job was not started because recent account
  payments have failed or your spending limit needs to be increased`. That was
  a GitHub billing outage, not a permissions problem; nothing in `ci.yml`
  needed to change. Dependabot PRs opened after billing was restored run and
  pass. Dependabot does not re-run CI on an existing PR by itself — comment
  `@dependabot rebase` on it (or merge `master` into it) to get a fresh run.
- **A `Docker · sandbox-*` job fails on `npm install` with `ERESOLVE`** — the
  bump breaks a peer-dependency contract in `sandbox/template/package.json`,
  which the runtime image installs without a lockfile. The React major is the
  usual culprit: `@react-three/fiber` 9 and `@react-three/drei` 10 need React
  19, and `react-dom` can never move without `react`. `dependabot.yml` groups
  those packages so they are at least proposed together; the bump itself is a
  deliberate wave, since the template is what model-authored Remotion code
  renders against.

Dependabot's own *security* update jobs (the `npm_and_yarn in /docs-site …`
runs in the Actions list) are separate from CI. They fail with
`security_update_not_possible` when the vulnerable package is only reachable
through a dependency Dependabot is not allowed to bump; listing the directory
in `dependabot.yml` so the parent gets regular version updates is the fix.

## Config files

| File | Purpose |
|------|---------|
| [`.golangci.yml`](../.golangci.yml) | Shared by both Go modules — golangci-lint walks up from its working directory to find it. `max-issues-per-linter`/`max-same-issues` are `0` so CI never silently truncates findings |
| [`.hadolint.yaml`](../.hadolint.yaml) | `failure-threshold: warning`. DL3018/DL3008 (apk/apt version pinning) are off by design; reproducibility comes from the base image tag, not from distro package pins |
| [`.github/dependabot.yml`](../.github/dependabot.yml) | Weekly updates for Actions, both Go modules, NuGet, the npm apps (`web`, `site`, `docs-site`, `sandbox/template`), and every Dockerfile base image. Packages that only work as a set are grouped so Dependabot proposes them as one PR: the `Microsoft.Extensions.*`/`Microsoft.Agents.*`/`OpenAI`/`Azure.AI.OpenAI`/`Anthropic` NuGet set, `@mantine/*`, `react`+`react-dom`+their types (in every npm directory), `remotion`+`@remotion/*`, `@react-three/*`, `@docusaurus/*` |

## Running the same checks locally

```bash
# Go — all modules
for m in api sandbox runner; do
  (cd $m && gofmt -l . && go vet ./... && go build ./... && go test ./... -race)
done
golangci-lint run ./...          # from inside api/, sandbox/ or runner/

# .NET
dotnet build inference/ReelBolt.sln -c Release
dotnet test  inference/ReelBolt.sln -c Release --no-build

# Next.js apps
for a in web site; do
  (cd $a && npm ci && npx tsc --noEmit && npm run lint && npm run build)
done

# Stripe catalog sync tool
(cd tools/stripe-catalog-sync && node --test)
node --test e2e/stripe-mock/server.test.mjs

# Infra
actionlint
shellcheck --severity=warning nginx/docker-entrypoint.sh caddy/docker-entrypoint.sh
hadolint --config .hadolint.yaml **/Dockerfile
docker compose config --quiet    # needs JWT_SIGNING_KEY + SANDBOX_API_TOKEN set
```

## Postgres-gated tests

Sixteen test classes in `inference/tests` need a real Postgres. They belong to the xUnit
collection `Postgres` and carry `Trait("Category", "Postgres")`, and they skip unless a connection
string is set in `REELBOLT_TEST_PG` or `REELBOLT_TEST_DATABASE_URL` (an Npgsql connection string).
CI sets neither, so these tests do not run in CI.

To run them, use the script. It starts a throwaway `postgres:16-alpine` container with
`max_connections=200`, runs the tests against it, and removes the container on exit:

```bash
inference/tests/run-postgres-tests.sh
```

Two optional environment variables override the container, for example to run two worktrees in
parallel: `REELBOLT_PGTEST_NAME` sets the container name (default `reelbolt-pgtest-<pid>`), and
`REELBOLT_PGTEST_MAX_CONNECTIONS` sets the server's `max_connections` (default 200):

```bash
REELBOLT_PGTEST_NAME=pgtest-a REELBOLT_PGTEST_MAX_CONNECTIONS=120 inference/tests/run-postgres-tests.sh
```

The test helper `PostgresTestEnvironment` caps every test connection pool at 10, so the collection
stays under the container's `max_connections`. The production pool caps are in
[`database-connections.md`](database-connections.md).

The procedure that ties a version bump to every deploy and public update is an operator document (internal).

## Deploys and running jobs

A deploy must not kill a running workflow. `infra/scripts/release.sh` (the on-host driver for the two-box
deployment, `two-box-deployment.md`) therefore counts the executions in Postgres that are `Queued` or `Running`
before it restarts anything:

- **`deploy` and `rollback` wait, then refuse.** The check runs after the images are built and tagged, right before
  the running stack is touched. It polls every `REELBOLT_DRAIN_POLL` seconds (15) for up to `--drain-timeout`
  / `REELBOLT_DRAIN_TIMEOUT` seconds (1800), logging the count, and then exits non-zero without changing anything,
  listing the executions (short id, status, start time). `--drain-timeout 0` refuses at once. Run it again when the
  jobs are done; the images are already built, so the retry is quick.
- **It fails closed.** If the database cannot be reached or answers something other than a number, the release
  refuses and says why. The control box asks its `postgres` container; the media box (which runs the engine and has no
  database) reads `DATABASE_CONNECTION_STRING` from `.env` and runs `psql` (or a throwaway `postgres:16-alpine`
  container when `psql` is not installed) with the password passed through the environment only. Nothing secret is
  printed.
- **`--force` is the emergency override** (`deploy --force`, `rollback --force`). It counts once, prints which
  executions it is about to interrupt, and goes ahead; if it cannot count it says so and goes ahead anyway. The
  engine re-queues an interrupted run once on its own (`workflow-execution-optimization.md`, "Auto-resume"); anything
  the sweeper cannot resume fails with Resume on offer. `deploy <sha>` re-executes the freshly checked-out script and
  carries `--force` and the timeout through; a stray `REELBOLT_DRAIN_FORCE` in the environment does nothing.
- **Version pre-flight (opt-in).** With `REELBOLT_REQUIRE_VERSION_RAISED=1`, `deploy` and `prepare` first run
  `check-version.sh` (surfaces equal `VERSION`) and `infra/scripts/check-version-raised.sh` (`VERSION` was raised
  past the highest local `v*` tag by semver precedence, or is the tag already at HEAD, as in a re-deploy), and refuse
  before touching the stack otherwise. The caller fetches tags; rollback never checks. Off by default (any other value
  logs that it is off); `REELBOLT_ALLOW_UNRAISED_VERSION=1` overrides a refusal with a loud warning.
- **Known limits.** Runs submitted between the check and the restart are not covered, and new runs keep starting while
  the guard waits (pausing admissions is the platform kill switch, `platform-kill-switches.md`). The GitHub Actions
  deploy (`deploy.yml`, `infra/compose/host.sh`) does not run this guard; only `release.sh` does.

That is the **legacy mode**, which an unadopted box keeps. On a box that has been moved to blue-green slots with
`release.sh adopt --yes`, `deploy` and `rollback` do not wait for or refuse on `Queued`/`Running` runs: the new
release starts in a second slot and the old engine finishes its runs there, up to 8 hours. `--force` then skips
the drain and stops the old slot at once. See an operator document.

The guard is pinned by `infra/scripts/tests/release-path.test.sh` (section 13), run by the `infra-lint` job.

## Expand and contract migrations

Blue-green deploys run the old and the new release against one database for as long as a slot drains, so a
migration may only expand the schema (add nullable or defaulted columns and new tables). Dropping, renaming or
tightening ships in a later release. `MigrationExpandOnlyGuardTests` fails the `dotnet` job for a new migration
that does otherwise; a deliberate contract step carries a `// contract-migration(<CheckName>): <reason>` comment, which exempts only that check. Message
contracts and API-to-engine calls must also tolerate one release of skew. The full rule and a worked example are
in an operator document.

## Known gaps

- **`api/` has no tests.** `go test ./...` passes trivially there (`[no test
  files]`); the gate exists so the first test added is enforced from then on.
  `sandbox/` has `main_test.go` and it passes.
- **No integration tests.** Nothing in CI starts Postgres, RabbitMQ, or the object store (Garage).
  The `dotnet` job runs the WorkflowEngine unit tests (EFCore.InMemory + Moq)
  only; the Postgres-gated tests run by hand (see "Postgres-gated tests").
- **Hosted timings are estimates.** The workflows have been linted with actionlint; the
  resource budget above is confirmed by the first hosted run.

## Protecting the scanner itself (public repository)

On `pull_request`, GitHub runs the PR's own copy of `secret-scan.yml` and `.github/scripts/*`, so a pull request can edit the scanner. Only repository settings close that gap. In the public repository:

1. Add `.github/CODEOWNERS` with the maintainers' handles as owners of `/.github/`, `/.gitleaks.toml`, `/.gitleaksignore`, `**/.gitattributes` and `/tools/open-source-export/`.
2. Create a ruleset on the default branch: require a pull request, require code-owner review, dismiss stale approvals, require the status checks `gitleaks` and `scanner trust-boundary test`, block force pushes and deletion.
3. Under Actions settings, require approval before workflows run for all outside contributors.

The scan reads attributes from git's empty tree (`GIT_ATTR_SOURCE`, git 2.40 or newer), because a PR-supplied `.gitattributes` with `* -diff` would otherwise hide a leak from `git log -p`; the trust test covers that case.

## Engine on Windows

Workflow `engine-windows` (`.github/workflows/engine-windows.yml`) runs on `windows-latest` for a manual dispatch and for a PR that touches `inference/**`, `cli/**`, `infra/scripts/windows/**` or the workflow. It needs no secrets and reads with `contents: read`. Each step is named for the result it proves:

| Step | What it proves |
|------|----------------|
| Install pinned ffmpeg and ffprobe | `infra/scripts/windows/install-ffmpeg.ps1` downloads the `eugeneware/ffmpeg-static` win32-x64 archives and checks their SHA-256; the absolute paths reach later steps as `ENGINE_FFMPEG` and `ENGINE_FFPROBE` |
| Publish win-x64 | `dotnet publish -r win-x64` of `ReelBolt.Engine.Host` (SDK from `inference/global.json`) |
| Engine version | `reelbolt-engine.exe version` prints a version |
| Engine doctor | `smoke-doctor.ps1`: `doctor --ffmpeg --ffprobe` exits 0 and reports both tools |
| Engine serve handshake and bearer GET | `smoke-serve.ps1`: `serve --root <tmp> --port 0` prints a loopback handshake whose pid is the process, a GET with the token answers 200, one without answers 401, then the process is stopped |
| Engine mcp initialize and tools/list | `smoke-mcp.ps1`: `mcp` over stdio answers `initialize` and `tools/list`, and exits when stdin closes |
| Tests Engine.Core, Engine.Host, Engine.Local | `dotnet test` per project, trx files uploaded as `engine-windows-test-results` |
| Go cli engine package | `go test ./internal/engine/...` on Windows |

Every step is blocking: a red Windows test turns the job red. The Engine.Host, Engine.Local and Go test steps run even when an earlier step failed (`if: ${{ !cancelled() }}`), so one failure never hides the others, and the job is still red when any of them failed. The serve smoke stops the engine with `Stop-Process`; a Ctrl+C shutdown is not exercised on Windows. The three smoke scripts take the engine path as a parameter so the release workflow can reuse them. The workflow is not part of the `ci` aggregate. Restore and build of the three test projects is its own step before the smoke steps, so a smoke failure never skips them, and `run-dotnet-tests.ps1` fails a test step when the trx file is missing or reports zero tests, so a test step can no longer succeed without running anything.

## Editor E2E is advisory

The editor E2E (`E2E · editor v2 (1/4..4/4)`, job `editor-e2e`) still runs and reports on every push and on every PR that touches the editor, and its HTML report and diagnostics are still uploaded. It is not in the `needs` list of the `ci` aggregate, so a red shard does not fail `CI` and does not block a merge. Reason: about 3,000 tests on shared hosted runners produce one or two different flaky failures on almost every run, which made the required check unreliable. A real regression is still visible as a red check on the PR; read it before merging editor changes.

Every other job in the aggregate (including `runner-e2e`, a separate suite that passes reliably) stays blocking, and `CI` still fails when any of them fails. The job name and shard names are unchanged, so branch rulesets that require `CI` are unaffected.

To promote it back: after 20 consecutive green runs on `master` (all four shards, no re-runs), add `editor-e2e` back to the `needs` list of the `ci` job and remove this section.
