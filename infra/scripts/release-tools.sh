#!/usr/bin/env bash
set -euo pipefail

repo="${RELEASE_REPO:-ReelBolt/reelbolt}"
issuer="https://token.actions.githubusercontent.com"
bundle_name="SHA256SUMS.sigstore.bundle"

usage() {
  cat <<'USAGE'
usage: release-tools.sh sums DIR
       release-tools.sh sign DIR
       release-tools.sh verify DIR WORKFLOW_FILE REF
       release-tools.sh default-branch SHA
       release-tools.sh notes KIND TAG WORKFLOW_FILE

sums            SHA256SUMS over every file in DIR, then checked
sign            cosign keyless signature of SHA256SUMS (needs a GitHub OIDC token)
verify          cosign verify-blob against that workflow and git ref (refs/tags/X, or refs/heads/X for a dry run), then sha256sum -c
default-branch  refuse unless SHA is reachable from origin/$DEFAULT_BRANCH (env, required)
notes           release notes (markdown) on stdout

RELEASE_REPO (default ReelBolt/reelbolt) names the repository in the signing identity.
USAGE
}

fail() {
  printf 'release-tools: %s\n' "$1" >&2
  exit "${2:-1}"
}

require_dir() {
  [ -d "${1:-}" ] || fail "$1 is not a directory" 2
}

identities_file="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/release-identities.txt"

tag_prefix_of() {
  local prefix
  prefix="$(awk -v wf="$1" '$2 == wf { print $3 }' "$identities_file")"
  [ -n "$prefix" ] || fail "$1 is not listed in $identities_file" 2
  printf '%s' "$prefix"
}

version_pattern='[0-9]+\.[0-9]+\.[0-9]+([-+][0-9A-Za-z.+-]+)?'

regex_escape() {
  printf '%s' "$1" | sed 's/[][\.^$*+?(){}|]/\\&/g'
}

cmd_sums() {
  local dir="${1:-}"
  require_dir "$dir"
  (
    cd "$dir"
    rm -f SHA256SUMS "$bundle_name"
    local files=()
    while IFS= read -r -d '' f; do files+=("${f#./}"); done < <(find . -maxdepth 1 -type f -print0 | sort -z)
    [ "${#files[@]}" -gt 0 ] || fail "$dir holds no assets" 1
    sha256sum -- "${files[@]}" > SHA256SUMS
    sha256sum -c SHA256SUMS
  )
}

cmd_sign() {
  local dir="${1:-}"
  require_dir "$dir"
  [ -f "$dir/SHA256SUMS" ] || fail "$dir/SHA256SUMS is missing" 1
  command -v cosign >/dev/null 2>&1 || fail "cosign is not installed" 1
  cosign sign-blob --yes --bundle "$dir/$bundle_name" "$dir/SHA256SUMS" >/dev/null
  [ -s "$dir/$bundle_name" ] || fail "cosign wrote no bundle" 1
}

cmd_verify() {
  local dir="${1:-}" workflow="${2:-}" ref="${3:-}"
  require_dir "$dir"
  case "$ref" in
    refs/tags/* | refs/heads/*) ;;
    *) fail "verify needs DIR WORKFLOW_FILE REF (refs/tags/... or refs/heads/...)" 2 ;;
  esac
  [ -n "$workflow" ] || fail "verify needs a workflow file" 2
  local prefix trigger
  prefix="$(tag_prefix_of "$workflow")"
  case "$ref" in
    refs/tags/*)
      grep -Eq "^$(regex_escape "$prefix")${version_pattern}\$" <<<"${ref#refs/tags/}" \
        || fail "$ref is not a $prefix tag of a dotted version" 2
      trigger=push
      ;;
    *) trigger=workflow_dispatch ;;
  esac
  command -v cosign >/dev/null 2>&1 || fail "cosign is not installed" 1
  local identity
  identity="^https://github\\.com/$(regex_escape "$repo")/\\.github/workflows/$(regex_escape "$workflow")@$(regex_escape "$ref")\$"
  cosign verify-blob \
    --bundle "$dir/$bundle_name" \
    --certificate-identity-regexp "$identity" \
    --certificate-oidc-issuer "$issuer" \
    --certificate-github-workflow-repository "$repo" \
    --certificate-github-workflow-trigger "$trigger" \
    "$dir/SHA256SUMS"
  (cd "$dir" && sha256sum -c SHA256SUMS)
}

cmd_default_branch() {
  local sha="${1:-}"
  [ -n "$sha" ] || fail "default-branch needs a commit SHA" 2
  local branch="${DEFAULT_BRANCH:-}"
  [ -n "$branch" ] || fail "DEFAULT_BRANCH is empty; refusing to publish" 1
  git check-ref-format --branch "$branch" >/dev/null 2>&1 || fail "DEFAULT_BRANCH is not a valid branch name; refusing to publish" 1
  git fetch --no-tags origin "$branch" 2>/dev/null || fail "cannot fetch origin/$branch; refusing to publish" 1
  git merge-base --is-ancestor "$sha" "origin/$branch" \
    || fail "the tagged commit is not reachable from the default branch $branch; refusing to publish" 1
  printf 'the tagged commit is reachable from %s\n' "$branch"
}

cmd_notes() {
  local kind="${1:-}" tag="${2:-}" workflow="${3:-}"
  [ -n "$kind" ] && [ -n "$tag" ] && [ -n "$workflow" ] || fail "notes needs KIND TAG WORKFLOW_FILE" 2
  local exact_identity="https://github.com/${repo}/.github/workflows/${workflow}@refs/tags/${tag}"
  local scope
  case "$kind" in
    engine) scope=$'- The engine ships for linux-x64, linux-arm64, linux-musl-x64 and win-x64. Windows on Arm is not supported, and there is no macOS engine in this release.\n- The Windows zip is UNSIGNED: Windows SmartScreen will show a warning the first time you run it.' ;;
    runner) scope=$'- The runner ships for Linux and Windows x64. The Windows package holds the runner, the local engine and local editor, and is UNSIGNED: Windows SmartScreen will show a warning the first time you run it.\n- The runner does not update itself. To update, download the newer release and install it by hand.\n- There is no macOS runner or engine in this release.' ;;
    *) scope=$'- The command line ships builds for macOS, Linux and Windows. The Windows binaries are UNSIGNED: Windows SmartScreen will show a warning the first time you run them. The macOS builds are not notarized.' ;;
  esac
  cat <<NOTES
ReelBolt ${kind} ${tag}

This is an early release.

${scope}
- Check the checksum below before you run anything.

## Verify your download

Every file is listed in SHA256SUMS. Put the file you downloaded next to SHA256SUMS and run:

    sha256sum -c --ignore-missing SHA256SUMS

On Windows PowerShell, compare the output of \`Get-FileHash -Algorithm SHA256 <file>\` with the line for that file in SHA256SUMS.

SHA256SUMS is signed with cosign (keyless, GitHub OIDC), and the signature is published as ${bundle_name}. To check that this file really was produced by the public release workflow of ${repo}:

    cosign verify-blob \\
      --bundle ${bundle_name} \\
      --certificate-identity '${exact_identity}' \\
      --certificate-oidc-issuer ${issuer} \\
      --certificate-github-workflow-repository ${repo} \\
      --certificate-github-workflow-trigger push \\
      SHA256SUMS

Check SHA256SUMS first, then the files against it.
NOTES
}

main() {
  local sub="${1:-}"
  [ $# -gt 0 ] && shift
  case "$sub" in
    sums) cmd_sums "$@" ;;
    sign) cmd_sign "$@" ;;
    verify) cmd_verify "$@" ;;
    default-branch) cmd_default_branch "$@" ;;
    notes) cmd_notes "$@" ;;
    -h | --help | "") usage; [ -n "$sub" ] ;;
    *) fail "unknown subcommand $sub" 2 ;;
  esac
}

main "$@"
