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
       release-tools.sh channels VERSION
       release-tools.sh version-cmp A B
       release-tools.sh feed-assemble DIST FEED VERSION TAG
       release-tools.sh feed-sign FEED
       release-tools.sh feed-verify DIST FEED VERSION
       release-tools.sh feed-decision VERSION [PUBLISHED_MANIFEST]
       release-tools.sh feed-notes CHANNEL

sums            SHA256SUMS over every file in DIR, then checked
sign            cosign keyless signature of SHA256SUMS (needs a GitHub OIDC token)
verify          cosign verify-blob against that workflow and git ref (refs/tags/X, or refs/heads/X for a dry run), then sha256sum -c
default-branch  refuse unless SHA is reachable from origin/$DEFAULT_BRANCH (env, required)
notes           release notes (markdown) on stdout
channels        the update channels a version is published to: "beta" for a pre-release, else "stable beta"
version-cmp     prints -1, 0 or 1 as A is older than, equal to or newer than B (semantic version precedence)
feed-assemble   FEED/<channel>/manifest.json for each channel, over the runner assets in DIST, downloaded from
                https://github.com/ReelBolt/reelbolt/releases/download/TAG
feed-sign       sign every FEED/<channel>/manifest.json with the key in the environment variable
                RUNNER_MANIFEST_SIGNING_KEY (and RUNNER_MANIFEST_MLDSA_SIGNING_KEY when set); the key is never
                written to disk or put on a command line
feed-verify     verify every manifest against RUNNER_RELEASE_PUBLIC_KEY_CURRENT (and RUNNER_RELEASE_PUBLIC_KEY_MLDSA
                when set), and that each artifact it names is a file of DIST/SHA256SUMS with the same digest
feed-decision   "replace" when VERSION may replace the published manifest (none, unverifiable, older or the
                same version), "keep" when the published one is newer and verifies (PUBLISHED_MANIFEST.sig,
                and .mldsa.sig when RUNNER_RELEASE_PUBLIC_KEY_MLDSA is set) against RUNNER_RELEASE_PUBLIC_KEY_CURRENT
feed-notes      notes of the rolling runner-update-CHANNEL release

RELEASE_REPO (default ReelBolt/reelbolt) names the repository in the signing identity.
REELBOLT_MANIFEST names the reelbolt-manifest binary the feed commands run (default: reelbolt-manifest on PATH).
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
    runner) scope=$'- The runner ships for Linux and Windows x64. The Windows package holds the runner, the local engine and local editor, and is UNSIGNED: Windows SmartScreen will show a warning the first time you run it.\n- The runner updates itself from the Windows installer and from the Linux tar.gz bundles: it reads the signed update manifest of the runner-update-stable (or runner-update-beta) release and installs a newer release only when the manifest signature and the SHA-256 of the file verify. The .deb, the AppImage and other installs tell you about a new release instead.\n- There is no macOS runner or engine in this release.' ;;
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

feed_download_base="https://github.com/ReelBolt/reelbolt/releases/download"
runner_version_re='^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$'

require_version() {
  [[ ${1:-} =~ $runner_version_re ]] || fail "'${1:-}' is not a dotted version (1.4.2 or 1.4.2-rc.1)" 2
}

manifest_tool() {
  "${REELBOLT_MANIFEST:-reelbolt-manifest}" "$@"
}

cmd_channels() {
  require_version "${1:-}"
  case "$1" in
    *-*) printf 'beta\n' ;;
    *) printf 'stable beta\n' ;;
  esac
}

compare_identifier() {
  local a="$1" b="$2" LC_ALL=C
  if [[ $a =~ ^[0-9]+$ && $b =~ ^[0-9]+$ ]]; then
    if ((10#$a < 10#$b)); then echo -1; elif ((10#$a > 10#$b)); then echo 1; else echo 0; fi
  elif [[ $a =~ ^[0-9]+$ ]]; then
    echo -1
  elif [[ $b =~ ^[0-9]+$ ]]; then
    echo 1
  elif [[ $a < $b ]]; then
    echo -1
  elif [[ $a > $b ]]; then
    echo 1
  else
    echo 0
  fi
}

cmd_version_cmp() {
  local a="${1:-}" b="${2:-}"
  require_version "$a"
  require_version "$b"
  local a_core="${a%%-*}" b_core="${b%%-*}" a_pre="" b_pre=""
  [[ $a == *-* ]] && a_pre="${a#*-}"
  [[ $b == *-* ]] && b_pre="${b#*-}"
  local -a ac bc
  IFS=. read -r -a ac <<<"$a_core"
  IFS=. read -r -a bc <<<"$b_core"
  local i r
  for i in 0 1 2; do
    r="$(compare_identifier "${ac[$i]}" "${bc[$i]}")"
    [ "$r" = 0 ] || { echo "$r"; return; }
  done
  if [ -z "$a_pre" ] && [ -z "$b_pre" ]; then echo 0; return; fi
  [ -z "$a_pre" ] && { echo 1; return; }
  [ -z "$b_pre" ] && { echo -1; return; }
  local -a ap bp
  IFS=. read -r -a ap <<<"$a_pre"
  IFS=. read -r -a bp <<<"$b_pre"
  for ((i = 0; i < ${#ap[@]} && i < ${#bp[@]}; i++)); do
    r="$(compare_identifier "${ap[$i]}" "${bp[$i]}")"
    [ "$r" = 0 ] || { echo "$r"; return; }
  done
  if ((${#ap[@]} < ${#bp[@]})); then echo -1; elif ((${#ap[@]} > ${#bp[@]})); then echo 1; else echo 0; fi
}

cmd_feed_assemble() {
  local dist="${1:-}" feed="${2:-}" version="${3:-}" tag="${4:-}"
  require_dir "$dist"
  [ -n "$feed" ] && [ -n "$tag" ] || fail "feed-assemble needs DIST FEED VERSION TAG" 2
  require_version "$version"
  local channel
  for channel in $(cmd_channels "$version"); do
    mkdir -p "$feed/$channel"
    manifest_tool assemble-release -dir "$dist" -version "$version" -channel "$channel" \
      -url-base "$feed_download_base/$tag" -out "$feed/$channel/manifest.json" >/dev/null
    printf 'assembled %s/%s/manifest.json\n' "$feed" "$channel"
  done
}

feed_manifests() {
  local feed="$1"
  require_dir "$feed"
  local found=0 m
  for m in "$feed"/*/manifest.json; do
    [ -f "$m" ] || continue
    found=1
    printf '%s\n' "$m"
  done
  [ "$found" = 1 ] || fail "$feed holds no <channel>/manifest.json" 1
}

cmd_feed_sign() {
  local feed="${1:-}" m
  [ -n "${RUNNER_MANIFEST_SIGNING_KEY:-}" ] || fail "RUNNER_MANIFEST_SIGNING_KEY is empty; refusing to sign" 1
  [ -n "${RUNNER_RELEASE_PUBLIC_KEY_CURRENT:-}" ] || fail "RUNNER_RELEASE_PUBLIC_KEY_CURRENT is empty; refusing to sign" 1
  if [ -n "${RUNNER_MANIFEST_MLDSA_SIGNING_KEY:-}" ] && [ -z "${RUNNER_RELEASE_PUBLIC_KEY_MLDSA:-}" ]; then
    fail "RUNNER_MANIFEST_MLDSA_SIGNING_KEY is set without RUNNER_RELEASE_PUBLIC_KEY_MLDSA; set both or neither" 1
  fi
  if [ -z "${RUNNER_MANIFEST_MLDSA_SIGNING_KEY:-}" ] && [ -n "${RUNNER_RELEASE_PUBLIC_KEY_MLDSA:-}" ]; then
    fail "RUNNER_RELEASE_PUBLIC_KEY_MLDSA is set without RUNNER_MANIFEST_MLDSA_SIGNING_KEY; set both or neither" 1
  fi
  while IFS= read -r m; do
    manifest_tool sign -manifest "$m" -key-env RUNNER_MANIFEST_SIGNING_KEY \
      -expect-public "$RUNNER_RELEASE_PUBLIC_KEY_CURRENT" >/dev/null
    if [ -n "${RUNNER_MANIFEST_MLDSA_SIGNING_KEY:-}" ]; then
      manifest_tool sign-mldsa -manifest "$m" -key-env RUNNER_MANIFEST_MLDSA_SIGNING_KEY >/dev/null
    fi
    printf 'signed %s\n' "$m"
  done < <(feed_manifests "$feed")
}

cmd_feed_verify() {
  local dist="${1:-}" feed="${2:-}" version="${3:-}" m channel
  require_dir "$dist"
  require_version "$version"
  [ -f "$dist/SHA256SUMS" ] || fail "$dist/SHA256SUMS is missing" 1
  [ -n "${RUNNER_RELEASE_PUBLIC_KEY_CURRENT:-}" ] || fail "RUNNER_RELEASE_PUBLIC_KEY_CURRENT is empty; nothing to verify against" 1
  command -v jq >/dev/null 2>&1 || fail "jq is not installed" 1
  local want_channels
  want_channels="$(cmd_channels "$version")"
  for channel in $want_channels; do
    [ -f "$feed/$channel/manifest.json" ] || fail "$feed/$channel/manifest.json is missing" 1
  done
  while IFS= read -r m; do
    channel="$(basename "$(dirname "$m")")"
    case " $want_channels " in *" $channel "*) ;; *) fail "$m is for channel $channel, which $version is not published to" 1 ;; esac
    manifest_tool verify -manifest "$m" -public-key "$RUNNER_RELEASE_PUBLIC_KEY_CURRENT" \
      -expect-version "$version" -expect-channel "$channel" >/dev/null || fail "$m does not verify against the public key" 1
    if [ -n "${RUNNER_RELEASE_PUBLIC_KEY_MLDSA:-}" ]; then
      manifest_tool verify-mldsa -manifest "$m" -public-key "$RUNNER_RELEASE_PUBLIC_KEY_MLDSA" >/dev/null \
        || fail "$m.mldsa.sig does not verify against the ML-DSA public key" 1
    fi
    local url digest name listed
    while IFS=$'\t' read -r url digest; do
      case "$url" in
        "$feed_download_base"/*) ;;
        *) fail "$m names $url, which is not a release download of this repository" 1 ;;
      esac
      name="${url##*/}"
      listed="$(awk -v n="$name" '$2 == n || $2 == "*" n { print $1 }' "$dist/SHA256SUMS")"
      [ -n "$listed" ] || fail "$m names $name, which is not a published asset" 1
      [ "$listed" = "$digest" ] || fail "$m gives $name the digest $digest, SHA256SUMS says $listed" 1
    done < <(jq -r '.artifacts[] | [.url, .sha256] | @tsv' "$m")
    printf 'verified %s\n' "$m"
  done < <(feed_manifests "$feed")
}

cmd_feed_decision() {
  local version="${1:-}" published="${2:-}"
  require_version "$version"
  if [ -z "$published" ] || [ ! -s "$published" ]; then
    echo replace
    return
  fi
  command -v jq >/dev/null 2>&1 || fail "jq is not installed" 1
  [ -n "${RUNNER_RELEASE_PUBLIC_KEY_CURRENT:-}" ] || fail "RUNNER_RELEASE_PUBLIC_KEY_CURRENT is empty; cannot check the published manifest" 1
  local verified=0
  if [ -s "$published.sig" ] && manifest_tool verify -manifest "$published" -sig "$published.sig" \
    -public-key "$RUNNER_RELEASE_PUBLIC_KEY_CURRENT" >/dev/null 2>&1; then
    verified=1
    if [ -n "${RUNNER_RELEASE_PUBLIC_KEY_MLDSA:-}" ]; then
      [ -s "$published.mldsa.sig" ] && manifest_tool verify-mldsa -manifest "$published" -sig "$published.mldsa.sig" \
        -public-key "$RUNNER_RELEASE_PUBLIC_KEY_MLDSA" >/dev/null 2>&1 || verified=0
    fi
  fi
  if [ "$verified" != 1 ]; then
    printf '::warning::the published manifest does not verify against the release public key; replacing it\n' >&2
    echo replace
    return
  fi
  local current
  current="$(jq -er '.version' "$published" 2>/dev/null)" || fail "$published has no readable version; fix the feed by hand" 1
  require_version "$current"
  if [ "$(cmd_version_cmp "$version" "$current")" = -1 ]; then
    printf '::warning::the feed already offers the signed release %s, newer than %s; left as it is\n' "$current" "$version" >&2
    echo keep
  else
    echo replace
  fi
}

cmd_feed_notes() {
  local channel="${1:-}"
  case "$channel" in stable | beta) ;; *) fail "feed-notes needs CHANNEL (stable or beta)" 2 ;; esac
  cat <<NOTES
This is the runner's ${channel} update feed, not a product release: download the runner from the versioned runner/v releases.

It holds only the signed update manifest (manifest.json, manifest.json.sig and, when present, manifest.json.mldsa.sig) of the newest ${channel} release. An installed runner reads it to find a newer release and refuses anything whose signature or SHA-256 does not verify. Every release workflow run replaces these files; the feed never moves to an older version.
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
    channels) cmd_channels "$@" ;;
    version-cmp) cmd_version_cmp "$@" ;;
    feed-assemble) cmd_feed_assemble "$@" ;;
    feed-sign) cmd_feed_sign "$@" ;;
    feed-verify) cmd_feed_verify "$@" ;;
    feed-decision) cmd_feed_decision "$@" ;;
    feed-notes) cmd_feed_notes "$@" ;;
    -h | --help | "") usage; [ -n "$sub" ] ;;
    *) fail "unknown subcommand $sub" 2 ;;
  esac
}

main "$@"
