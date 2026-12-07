#!/bin/sh
set -eu

REPO="ReelBolt/reelbolt"
SIGNER="release@reelbolt.ai"
NAMESPACE="reelbolt-release"
PUBLIC_KEY='release@reelbolt.ai namespaces="reelbolt-release" ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIPm+Wac8Fj6ql5JxU6jqFuR1qJgh9X8HjU13UCo1Neci'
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
                     install without verifying the signature of SHA256SUMS (only the SHA-256 is checked)

SHA256SUMS must carry a valid ssh-keygen signature (SHA256SUMS.sig) made with the pinned release key,
then the SHA-256 of the download is checked against it. Any failure installs nothing.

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
SKIP_SIGNATURE=0
[ "${REELBOLT_INSECURE_SKIP_SIGNATURE:-0}" = 1 ] && SKIP_SIGNATURE=1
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
      SKIP_SIGNATURE=1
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
  VERSION="$(grep -o '"tag_name"[[:space:]]*:[[:space:]]*"cli/v[^"]*"' "$WORK/releases.json" | head -n 1 | sed 's|.*"cli/v\([^"]*\)"|\1|')"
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
printf '  1. download SHA256SUMS and SHA256SUMS.sig from %s\n' "$BASE"
printf '  2. verify the signature of SHA256SUMS with ssh-keygen against the pinned release key\n'
printf '  3. download %s and check its SHA-256 against SHA256SUMS\n' "$ARCHIVE"
printf '  4. install reelbolt into %s\n' "$DEST"

fetch SHA256SUMS

if [ "$SKIP_SIGNATURE" -eq 1 ]; then
  printf 'WARNING: --insecure-skip-signature is set. The signature was NOT verified; only the SHA-256 was checked.\n' >&2
else
  fetch SHA256SUMS.sig
  ALLOWED="$WORK/allowed_signers"
  case "$BASE" in
    http://* | https://*) printf '%s\n' "$PUBLIC_KEY" > "$ALLOWED" ;;
    *)
      if [ -n "${REELBOLT_TEST_ALLOWED_SIGNERS:-}" ]; then
        cp "$REELBOLT_TEST_ALLOWED_SIGNERS" "$ALLOWED"
      else
        printf '%s\n' "$PUBLIC_KEY" > "$ALLOWED"
      fi
      ;;
  esac
  if ! grep -q 'ssh-ed25519 ' "$ALLOWED" || grep -q 'PLACEHOLDER_REPLACE_WITH_RELEASE_PUBLIC_KEY' "$ALLOWED"; then
    fail "this build of the installer has no signing key; nothing was installed" 3
  fi
  command -v ssh-keygen >/dev/null 2>&1 || fail "ssh-keygen is required to verify the release signature; nothing was installed" 3
  ssh-keygen -Y verify -f "$ALLOWED" -I "$SIGNER" -n "$NAMESPACE" -s "$WORK/SHA256SUMS.sig" < "$WORK/SHA256SUMS" >/dev/null 2>&1 \
    || fail "the signature of SHA256SUMS does not verify; nothing was installed" 4
  printf 'Signature verified.\n'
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
