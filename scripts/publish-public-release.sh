#!/bin/sh
# Publish the CLI and runner GitHub Releases from locally built, signed artefacts.
#
#   scripts/publish-public-release.sh --version 0.6.0 --commit <public sha> \
#       --cli-dist DIR --runner-dist DIR [--pubkey FILE] [--repo ReelBolt/reelbolt] [--execute]
#
# Without --execute it only checks everything and prints the commands (dry run).
# Order: CLI release first, then runner release. Both are pre-releases (public alpha).
# The tags cli/vX.Y.Z and runner-vX.Y.Z are created by gh at --commit, which must be
# a commit of the public repository that already contains the synced code.
set -eu

here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
root=$(CDPATH='' cd -- "$here/.." && pwd)
repo="ReelBolt/reelbolt"
pub="" version="" commit="" cli_dist="" runner_dist="" execute=0

die() { printf 'publish-public-release: %s\n' "$1" >&2; exit "${2:-1}"; }

while [ $# -gt 0 ]; do
  case "$1" in
    --version) version="${2:-}"; shift 2 ;;
    --commit) commit="${2:-}"; shift 2 ;;
    --cli-dist) cli_dist="${2:-}"; shift 2 ;;
    --runner-dist) runner_dist="${2:-}"; shift 2 ;;
    --pubkey) pub="${2:-}"; shift 2 ;;
    --repo) repo="${2:-}"; shift 2 ;;
    --execute) execute=1; shift ;;
    -h | --help) sed -n 2,11p "$0"; exit 0 ;;
    *) die "unknown argument $1" 2 ;;
  esac
done

case "$version" in
  [0-9]*.[0-9]*.[0-9]* ) ;;
  *) die "--version X.Y.Z is required" 2 ;;
esac
case "$version" in *[!0-9A-Za-z.-]*) die "bad version" 2 ;; esac
case "$commit" in
  *[!0-9a-f]* | "") die "--commit must be a full lowercase hex sha of the public repository" 2 ;;
esac
[ "${#commit}" -eq 40 ] || die "--commit must be 40 hex characters" 2
case "$repo" in */*) ;; *) die "--repo must be owner/name" 2 ;; esac
[ -d "$cli_dist" ] || die "--cli-dist is not a directory" 2
[ -d "$runner_dist" ] || die "--runner-dist is not a directory" 2

cli_tag="cli/v$version"
runner_tag="runner-v$version"
cli_notes="$root/docs/release/github-release-notes-cli-$version.md"
runner_notes="$root/docs/release/github-release-notes-runner-$version.md"
[ -n "$pub" ] || pub="$root/cli/release-signing.pub"
[ -f "$cli_notes" ] || die "missing $cli_notes"
[ -f "$runner_notes" ] || die "missing $runner_notes"
[ -f "$pub" ] || die "missing $pub"

verify_dist() {
  dir="$1"
  [ -f "$dir/SHA256SUMS" ] || die "$dir: SHA256SUMS missing"
  [ -f "$dir/SHA256SUMS.sig" ] || die "$dir: SHA256SUMS.sig missing (sign with ssh-keygen -Y sign -n reelbolt-release)"
  ssh-keygen -Y verify -f "$pub" -I release@reelbolt.ai -n reelbolt-release \
    -s "$dir/SHA256SUMS.sig" < "$dir/SHA256SUMS" >/dev/null || die "$dir: signature does not verify against cli/release-signing.pub"
  (cd "$dir" && sha256sum -c SHA256SUMS >/dev/null) || die "$dir: checksum mismatch"
  printf 'ok: %s signature and checksums\n' "$dir"
}

verify_dist "$cli_dist"
verify_dist "$runner_dist"

for f in install.sh install.ps1 "reelbolt_${version}_linux_amd64.tar.gz" "reelbolt_${version}_windows_amd64.zip"; do
  [ -f "$cli_dist/$f" ] || die "$cli_dist/$f missing"
done
for f in "reelbolt-runner_${version}_amd64.deb" "reelbolt-runner-${version}-linux-amd64.tar.gz"; do
  [ -f "$runner_dist/$f" ] || die "$runner_dist/$f missing"
done
ls "$runner_dist"/reelbolt-runner-"$version"-windows-amd64.* >/dev/null 2>&1 || die "no Windows runner file in $runner_dist"

command -v gh >/dev/null 2>&1 || die "gh is required"
gh api "repos/$repo/commits/$commit" --jq .sha >/dev/null || die "commit $commit is not in $repo (sync the public repository first)"
gh api "repos/$repo/contents/cli/release-signing.pub?ref=$commit" --jq .sha >/dev/null || die "commit $commit has no cli/ (the sync with the CLI code must be merged first)"
for t in "$cli_tag" "$runner_tag"; do
  if gh api "repos/$repo/git/ref/tags/$t" >/dev/null 2>&1; then die "tag $t already exists in $repo"; fi
done

assets() {
  dir="$1"
  listed=$(awk '{ print $2 }' "$dir/SHA256SUMS")
  for f in "$dir"/*; do
    [ -f "$f" ] || continue
    name=${f##*/}
    case "$name" in
      SHA256SUMS | SHA256SUMS.sig) continue ;;
    esac
    printf '%s\n' "$listed" | grep -Fxq -- "$name" || die "$dir/$name is not listed in the signed SHA256SUMS; remove it or rebuild into an empty folder"
  done
  for name in $listed; do
    [ -f "$dir/$name" ] || die "$dir/$name is listed in SHA256SUMS but missing"
    printf '%s\n' "$dir/$name"
  done
  printf '%s\n' "$dir/SHA256SUMS" "$dir/SHA256SUMS.sig"
}

run() {
  printf '+ %s\n' "$*"
  [ "$execute" -eq 1 ] && "$@"
  return 0
}

cli_files=$(assets "$cli_dist")
runner_files=$(assets "$runner_dist")
printf 'CLI assets:\n%s\nRunner assets:\n%s\n' "$cli_files" "$runner_files"

# shellcheck disable=SC2086
run gh release create "$cli_tag" $cli_files --repo "$repo" --target "$commit" --prerelease \
  --title "reelbolt $version" --notes-file "$cli_notes"
# shellcheck disable=SC2086
run gh release create "$runner_tag" $runner_files --repo "$repo" --target "$commit" --prerelease \
  --title "ReelBolt Runner $version" --notes-file "$runner_notes"

[ "$execute" -eq 1 ] || printf '\nDry run only. Add --execute to create the releases.\n'
