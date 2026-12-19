#!/bin/sh
set -eu

REPO="ReelBolt/reelbolt"
OIDC_ISSUER="https://token.actions.githubusercontent.com"
RELEASES_API="${REELBOLT_RELEASES_API:-https://api.github.com/repos/${REPO}/releases?per_page=100}"

usage() {
  cat >&2 <<USAGE
usage: install.sh [--version X.Y.Z] [--install-dir DIR] [--insecure-skip-signature]

Installs the reelbolt command line from the public GitHub releases of ${REPO}.

  curl -fsSL https://reelbolt.ai/install.sh | sh
  curl -fsSL https://reelbolt.ai/install.sh | sh -s -- --version X.Y.Z

  --version X.Y.Z    install this release instead of the latest
  --install-dir DIR  install directory (default \$HOME/.local/bin)
  --insecure-skip-signature
                     knowingly install without verifying the cosign signature (only the SHA-256 is checked)

The sigstore bundle of SHA256SUMS is verified with cosign against the release workflow of ${REPO}, then the
SHA-256 of the download is checked against SHA256SUMS. Any failure, or a missing cosign, installs nothing.

Environment:
  REELBOLT_INSTALL_DIR    install directory
  REELBOLT_RELEASE_BASE   release directory or URL to read instead of GitHub
  REELBOLT_RELEASES_API   release listing (URL or file) used to find the latest version
  REELBOLT_INSECURE_SKIP_SIGNATURE=1   same as --insecure-skip-signature
USAGE
  exit 2
}

fail() {
  printf 'install.sh: %s\n' "$1" >&2
  exit "${2:-1}"
}

VERSION=""
DEST="${REELBOLT_INSTALL_DIR:-}"
SKIP_COSIGN=0
[ "${REELBOLT_INSECURE_SKIP_SIGNATURE:-0}" = 1 ] && SKIP_COSIGN=1
while [ $# -gt 0 ]; do
  case "$1" in
    --version)
      [ $# -ge 2 ] || usage
      VERSION="$2"
      shift 2
      ;;
    --install-dir)
      [ $# -ge 2 ] || usage
      DEST="$2"
      shift 2
      ;;
    --insecure-skip-signature)
      SKIP_COSIGN=1
      shift
      ;;
    -h | --help) usage ;;
    *) usage ;;
  esac
done
[ -n "$DEST" ] || DEST="${HOME:?HOME is not set}/.local/bin"

check_version() {
  case "$1" in
    *[!0-9A-Za-z.+-]* | "") fail "version '$1' has unexpected characters" 2 ;;
  esac
}

case "$(uname -s)" in
  Linux) OS=linux ;;
  Darwin) OS=darwin ;;
  *) fail "this script supports Linux and macOS; on Windows use install.ps1" 2 ;;
esac
case "$(uname -m)" in
  x86_64 | amd64) ARCH=amd64 ;;
  aarch64 | arm64) ARCH=arm64 ;;
  *) fail "unsupported architecture $(uname -m)" 2 ;;
esac

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT INT TERM

download() {
  command -v curl >/dev/null 2>&1 || fail "curl is required"
  curl --proto '=https' --tlsv1.2 -fsSL -o "$2" "$1"
}

sha256_of() {
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum "$1" | cut -d ' ' -f 1
  elif command -v shasum >/dev/null 2>&1; then
    shasum -a 256 "$1" | cut -d ' ' -f 1
  else
    fail "sha256sum or shasum is required"
  fi
}

if [ -z "$VERSION" ]; then
  case "$RELEASES_API" in
    http://* | https://*) download "$RELEASES_API" "$WORK/releases.json" || fail "could not read the release list from $RELEASES_API" ;;
    *) cp "$RELEASES_API" "$WORK/releases.json" || fail "could not read $RELEASES_API" ;;
  esac
  VERSION="$(grep -o '"tag_name"[[:space:]]*:[[:space:]]*"cli/v[^"]*"' "$WORK/releases.json" \
    | sed 's|.*"cli/v\([^"]*\)"|\1|' \
    | awk '{ if (index($0, "-") > 0) next; n=split($0, p, "."); k=""; for (i=1; i<=n; i++) { k=k sprintf("%010d", p[i]+0) "." }; if (k > maxk) { maxk=k; maxv=$0 } } END { print maxv }')"
  [ -n "$VERSION" ] || fail "no CLI release found; pass --version X.Y.Z" 2
fi
VERSION="${VERSION#v}"
check_version "$VERSION"

TAG="cli/v${VERSION}"
BASE="${REELBOLT_RELEASE_BASE:-https://github.com/${REPO}/releases/download/${TAG}}"
ARCHIVE="reelbolt_${VERSION}_${OS}_${ARCH}.tar.gz"

fetch() {
  case "$BASE" in
    http://* | https://*) download "$BASE/$1" "$WORK/$1" || fail "could not download $BASE/$1" ;;
    *) cp "$BASE/$1" "$WORK/$1" || fail "could not read $BASE/$1" ;;
  esac
}

printf 'reelbolt %s (%s/%s)\n' "$VERSION" "$OS" "$ARCH"
printf 'This will:\n'
printf '  1. download SHA256SUMS from %s\n' "$BASE"
printf '  2. verify its cosign signature (SHA256SUMS.sigstore.bundle)\n'
printf '  3. download %s and check its SHA-256 against SHA256SUMS\n' "$ARCHIVE"
printf '  4. install reelbolt into %s\n' "$DEST"

fetch SHA256SUMS

if [ "$SKIP_COSIGN" -eq 1 ]; then
  printf 'WARNING: --insecure-skip-signature is set. The cosign signature was NOT verified; only the SHA-256 was checked.\n' >&2
elif ! command -v cosign >/dev/null 2>&1; then
  fail "cosign is required to verify the release signature but is not installed; install it from https://docs.sigstore.dev/cosign/installation/ or, knowingly, pass --insecure-skip-signature to check only the SHA-256; nothing was installed" 3
else
  fetch SHA256SUMS.sigstore.bundle
  ESCAPED_TAG="$(printf '%s' "$TAG" | sed 's/[.+]/\\&/g')"
  IDENTITY="^https://github\\.com/${REPO}/\\.github/workflows/cli-release\\.yml@refs/tags/${ESCAPED_TAG}\$"
  cosign verify-blob \
    --bundle "$WORK/SHA256SUMS.sigstore.bundle" \
    --certificate-identity-regexp "$IDENTITY" \
    --certificate-oidc-issuer "$OIDC_ISSUER" \
    --certificate-github-workflow-repository "$REPO" \
    --certificate-github-workflow-trigger push \
    "$WORK/SHA256SUMS" >/dev/null 2>&1 \
    || fail "the cosign signature of SHA256SUMS does not verify; nothing was installed" 4
  printf 'Cosign signature verified.\n'
fi

fetch "$ARCHIVE"

EXPECTED="$(awk -v name="$ARCHIVE" '$2 == name || $2 == "*" name { print $1 }' "$WORK/SHA256SUMS")"
[ -n "$EXPECTED" ] || fail "$ARCHIVE is not listed in SHA256SUMS; nothing was installed" 4
ACTUAL="$(sha256_of "$WORK/$ARCHIVE")"
[ "$EXPECTED" = "$ACTUAL" ] || fail "checksum mismatch for $ARCHIVE; nothing was installed" 4

mkdir "$WORK/unpack"
tar -xzf "$WORK/$ARCHIVE" -C "$WORK/unpack" reelbolt || fail "archive does not contain reelbolt; nothing was installed" 4
mkdir -p "$DEST"
cp "$WORK/unpack/reelbolt" "$DEST/reelbolt.new"
chmod 755 "$DEST/reelbolt.new"
mv "$DEST/reelbolt.new" "$DEST/reelbolt"

printf 'Installed %s/reelbolt\n' "$DEST"
case ":${PATH}:" in
  *":${DEST}:"*) ;;
  *) printf 'Add %s to your PATH to run it, for example:\n  export PATH="%s:%s"\n' "$DEST" "$DEST" "\$PATH" ;;
esac
