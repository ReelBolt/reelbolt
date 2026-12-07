#!/bin/sh
set -eu

GORELEASER_VERSION="2.20.4"
LICENSE_URL="https://raw.githubusercontent.com/ReelBolt/reelbolt/main/LICENSE"

usage() {
  cat >&2 <<USAGE
usage: release-local.sh --version X.Y.Z (--signing-key PATH | --unsigned-dry-run) [--license PATH] [--out DIR]

Builds the CLI release assets the way .github/workflows/cli-release.yml does, without publishing:
GoReleaser ${GORELEASER_VERSION} with publishing, signing and the clean-tree check skipped, then install.sh and install.ps1 are
added to the output and to SHA256SUMS, SHA256SUMS is signed with ssh-keygen into SHA256SUMS.sig and the
signature is verified against cli/release-signing.pub, and every asset is checked against SHA256SUMS.

  --version X.Y.Z  the release version (required)
  --signing-key PATH  private ed25519 key that signs SHA256SUMS (never copied or printed; must be outside the repo)
  --unsigned-dry-run  build without signing and without the release key check; the output must not be published
  --license PATH   AGPL LICENSE file to use when the repository root has none
                   (default: downloaded from ${LICENSE_URL})
  --out DIR        where to put the assets (default cli/dist)

The LICENSE is copied to the repository root only for the build and removed afterwards.
Upload with: gh release create cli/vX.Y.Z DIR/* --repo ReelBolt/reelbolt --prerelease
USAGE
  exit 2
}

fail() {
  printf 'release-local.sh: %s\n' "$1" >&2
  exit 1
}

VERSION=""
LICENSE_SRC=""
OUT=""
SIGNING_KEY=""
DRY_RUN=0
while [ $# -gt 0 ]; do
  case "$1" in
    --version)
      [ $# -ge 2 ] || usage
      VERSION="$2"
      shift 2
      ;;
    --license)
      [ $# -ge 2 ] || usage
      LICENSE_SRC="$2"
      shift 2
      ;;
    --signing-key)
      [ $# -ge 2 ] || usage
      SIGNING_KEY="$2"
      shift 2
      ;;
    --unsigned-dry-run)
      DRY_RUN=1
      shift
      ;;
    --out)
      [ $# -ge 2 ] || usage
      OUT="$2"
      shift 2
      ;;
    *) usage ;;
  esac
done

[ -n "$VERSION" ] || usage
case "$VERSION" in
  v*) VERSION="${VERSION#v}" ;;
esac
case "$VERSION" in
  [0-9]*.[0-9]*.[0-9]*) ;;
  *) fail "version '$VERSION' is not X.Y.Z" ;;
esac
case "$VERSION" in
  *[!0-9A-Za-z.+-]*) fail "version '$VERSION' has unexpected characters" ;;
esac

CLI_DIR="$(cd "$(dirname "$0")/.." && pwd)"
REPO_DIR="$(cd "$CLI_DIR/.." && pwd)"
TAG="v${VERSION}"

if [ "$DRY_RUN" -eq 0 ]; then
  [ -n "$SIGNING_KEY" ] || usage
  [ -f "$SIGNING_KEY" ] || fail "signing key $SIGNING_KEY does not exist"
  case "$(cd "$(dirname "$SIGNING_KEY")" && pwd)/" in
    "$REPO_DIR"/*) fail "the signing key must not be inside the repository" ;;
  esac
  command -v ssh-keygen >/dev/null 2>&1 || fail "ssh-keygen is required to sign"
  sh "$CLI_DIR/scripts/check-release-key.sh" || fail "the release public key is not set up; nothing was built"
fi

[ -f "$CLI_DIR/install.sh" ] && [ -f "$CLI_DIR/install.ps1" ] || fail "cli/install.sh and cli/install.ps1 must both exist"

WORK="$(mktemp -d)"
ADDED_LICENSE=0
CREATED_TAG=0
# shellcheck disable=SC2329
cleanup() {
  [ "$ADDED_LICENSE" -eq 1 ] && rm -f "$REPO_DIR/LICENSE"
  [ "$CREATED_TAG" -eq 1 ] && git -C "$REPO_DIR" tag -d "$TAG" >/dev/null 2>&1
  rm -f "$CLI_DIR/LICENSE"
  chmod -R u+w "$WORK" 2>/dev/null
  rm -rf "$WORK"
  return 0
}
trap cleanup EXIT INT TERM

if [ ! -f "$REPO_DIR/LICENSE" ]; then
  if [ -z "$LICENSE_SRC" ]; then
    command -v curl >/dev/null 2>&1 || fail "curl is required to download the LICENSE; pass --license PATH"
    LICENSE_SRC="$WORK/LICENSE"
    curl --proto '=https' --tlsv1.2 -fsSL -o "$LICENSE_SRC" "$LICENSE_URL" || fail "could not download $LICENSE_URL; pass --license PATH"
  fi
  [ -s "$LICENSE_SRC" ] || fail "LICENSE file $LICENSE_SRC is missing or empty"
  grep -q 'GNU AFFERO GENERAL PUBLIC LICENSE' "$LICENSE_SRC" || fail "$LICENSE_SRC is not the AGPL text"
  cp "$LICENSE_SRC" "$REPO_DIR/LICENSE"
  ADDED_LICENSE=1
fi

if git -C "$REPO_DIR" rev-parse -q --verify "refs/tags/$TAG" >/dev/null; then
  [ "$(git -C "$REPO_DIR" rev-parse "refs/tags/$TAG^{commit}")" = "$(git -C "$REPO_DIR" rev-parse HEAD)" ] || fail "tag $TAG already exists and does not point at HEAD"
else
  git -C "$REPO_DIR" tag "$TAG"
  CREATED_TAG=1
fi

rm -rf "$CLI_DIR/dist"

run_goreleaser() {
  if command -v goreleaser >/dev/null 2>&1 && goreleaser --version 2>/dev/null | grep -q "$GORELEASER_VERSION"; then
    (cd "$CLI_DIR" && GORELEASER_CURRENT_TAG="$TAG" goreleaser release --clean --skip=publish,sign,validate)
    return
  fi
  command -v docker >/dev/null 2>&1 || fail "goreleaser $GORELEASER_VERSION or docker is required"
  mkdir -p "$WORK/home"
  GIT_COMMON="$(cd "$REPO_DIR" && cd "$(git rev-parse --git-common-dir)" && pwd)"
  docker run --rm \
    --user "$(id -u):$(id -g)" \
    -e HOME=/tmp/home \
    -e GOCACHE=/tmp/home/.cache/go-build \
    -e GOPATH=/tmp/home/go \
    -e GORELEASER_CURRENT_TAG="$TAG" \
    -e GIT_CONFIG_COUNT=1 \
    -e GIT_CONFIG_KEY_0=safe.directory \
    -e GIT_CONFIG_VALUE_0='*' \
    -v "$WORK/home:/tmp/home" \
    -v "$REPO_DIR:$REPO_DIR" \
    -v "$GIT_COMMON:$GIT_COMMON" \
    -w "$CLI_DIR" \
    "goreleaser/goreleaser:v${GORELEASER_VERSION}" \
    release --clean --skip=publish,sign,validate
}

run_goreleaser

DIST="$CLI_DIR/dist"
[ -f "$DIST/SHA256SUMS" ] || fail "GoReleaser did not produce dist/SHA256SUMS"

cp "$CLI_DIR/install.sh" "$CLI_DIR/install.ps1" "$DIST/"
(cd "$DIST" && sha256sum install.sh install.ps1 >> SHA256SUMS)

if [ "$DRY_RUN" -eq 0 ]; then
  (cd "$DIST" && ssh-keygen -Y sign -f "$SIGNING_KEY" -n reelbolt-release SHA256SUMS >/dev/null) || fail "could not sign SHA256SUMS"
  ssh-keygen -Y verify -f "$CLI_DIR/release-signing.pub" -I release@reelbolt.ai -n reelbolt-release -s "$DIST/SHA256SUMS.sig" < "$DIST/SHA256SUMS" >/dev/null \
    || fail "SHA256SUMS.sig does not verify against cli/release-signing.pub; is the signing key the pinned one?"
  printf 'SHA256SUMS.sig verifies against cli/release-signing.pub\n'
fi

if [ -n "$OUT" ]; then
  mkdir -p "$OUT"
  for item in "$DIST"/*.tar.gz "$DIST"/*.zip "$DIST"/*.deb "$DIST"/*.rpm "$DIST"/SHA256SUMS "$DIST"/SHA256SUMS.sig "$DIST"/install.sh "$DIST"/install.ps1; do
    [ -e "$item" ] || continue
    cp "$item" "$OUT/"
  done
  rm -rf "$DIST"
  DIST="$OUT"
fi

(cd "$DIST" && sha256sum -c SHA256SUMS)

printf '\nAssets for cli/v%s in %s:\n' "$VERSION" "$DIST"
for item in "$DIST"/*.tar.gz "$DIST"/*.zip "$DIST"/*.deb "$DIST"/*.rpm "$DIST"/SHA256SUMS "$DIST"/SHA256SUMS.sig "$DIST"/install.sh "$DIST"/install.ps1; do
  [ -e "$item" ] || continue
  printf '  %s\n' "$(basename "$item")"
done
[ "$DRY_RUN" -eq 1 ] && printf '\nUNSIGNED DRY RUN: do not publish these files; the installers refuse them.\n'
exit 0
