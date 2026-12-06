#!/bin/sh
set -eu

HERE="$(cd "$(dirname "$0")" && pwd)"
SCRIPT="$HERE/../install.sh"
ROOT="$(mktemp -d)"
trap 'rm -rf "$ROOT"' EXIT INT TERM

VERSION=9.9.9
case "$(uname -m)" in
  aarch64 | arm64) ARCH=arm64 ;;
  *) ARCH=amd64 ;;
esac

REL="$ROOT/release"
mkdir -p "$REL" "$ROOT/stage" "$ROOT/darwinbin" "$ROOT/nossh" "$ROOT/withssh"
printf '#!/bin/sh\necho fake reelbolt\n' > "$ROOT/stage/reelbolt"
chmod 755 "$ROOT/stage/reelbolt"
for target in "linux_${ARCH}" darwin_arm64 darwin_amd64; do
  tar -czf "$REL/reelbolt_${VERSION}_${target}.tar.gz" -C "$ROOT/stage" reelbolt
done
(cd "$REL" && sha256sum ./*.tar.gz | sed 's| \./| |' > SHA256SUMS)

cat > "$ROOT/listing.json" <<LISTING
[
  {"tag_name": "runner-v0.3.0", "prerelease": true},
  {"tag_name": "cli/v${VERSION}", "prerelease": true},
  {"tag_name": "cli/v9.9.8", "prerelease": true}
]
LISTING
printf '[{"tag_name": "runner-v0.3.0"}]' > "$ROOT/listing-nocli.json"

cat > "$ROOT/darwinbin/uname" <<'UNAME'
#!/bin/sh
case "$1" in
  -s) echo Darwin ;;
  -m) echo arm64 ;;
  *) echo Darwin ;;
esac
UNAME
chmod 755 "$ROOT/darwinbin/uname"

for tool in sh awk grep sed cut head tar gzip mktemp cp mv chmod mkdir rm uname dirname cat sha256sum basename tr; do
  ln -s "$(command -v "$tool")" "$ROOT/nossh/$tool"
  ln -s "$(command -v "$tool")" "$ROOT/withssh/$tool"
done
ln -s "$(command -v ssh-keygen)" "$ROOT/withssh/ssh-keygen"
NOSSH_PATH="$ROOT/nossh"
SSH_PATH="$ROOT/withssh"

ssh-keygen -q -t ed25519 -N "" -f "$ROOT/release.key" >/dev/null
ssh-keygen -q -t ed25519 -N "" -f "$ROOT/other.key" >/dev/null
printf 'release@reelbolt.ai namespaces="reelbolt-release" %s\n' "$(cut -d ' ' -f 1,2 "$ROOT/release.key.pub")" > "$ROOT/allowed_signers"

sign() {
  rm -f "$REL/SHA256SUMS.sig"
  (cd "$REL" && ssh-keygen -Y sign -q -f "$1" -n reelbolt-release SHA256SUMS >/dev/null 2>&1)
}
sign "$ROOT/release.key"

failures=0
check() {
  if [ "$2" = ok ]; then
    printf 'ok   %s\n' "$1"
  else
    printf 'FAIL %s\n' "$1"
    failures=$((failures + 1))
  fi
}

export REELBOLT_RELEASE_BASE="$REL"
export REELBOLT_RELEASES_API="$ROOT/listing.json"
export REELBOLT_TEST_ALLOWED_SIGNERS="$ROOT/allowed_signers"

installs() {
  [ -x "$1/reelbolt" ] && [ "$("$1/reelbolt")" = "fake reelbolt" ]
}

expect_refusal() {
  name="$1"
  dir="$2"
  pattern="$3"
  if [ "$rc" -ne 0 ] && [ ! -e "$dir" ] && grep -q "$pattern" "$ROOT/out"; then
    check "$name" ok
  else
    check "$name" no
  fi
}

REAL_KEY="$(grep -o 'ssh-ed25519 [A-Za-z0-9+/=]*' "$SCRIPT" | head -n 1)"
PLACEHOLDER_KEY='ssh-ed25519 PLACEHOLDER_REPLACE_WITH_RELEASE_PUBLIC_KEY'
mkdir -p "$ROOT/ph/scripts"
for f in install.sh install.ps1 release-signing.pub; do
  sed "s|$REAL_KEY|$PLACEHOLDER_KEY|" "$HERE/../$f" > "$ROOT/ph/$f"
done
cp "$HERE/../scripts/check-release-key.sh" "$ROOT/ph/scripts/"

set +e

REELBOLT_INSTALL_DIR="$ROOT/latest" PATH="$SSH_PATH" sh "$SCRIPT" >"$ROOT/out" 2>&1
rc=$?
if [ "$rc" -eq 0 ] && installs "$ROOT/latest" && grep -q "reelbolt ${VERSION} " "$ROOT/out" && grep -q 'Signature verified' "$ROOT/out" && ! grep -q WARNING "$ROOT/out"; then
  check "default resolves the latest cli release, verifies the signature and installs" ok
else
  check "default resolves the latest cli release, verifies the signature and installs" no
fi

REELBOLT_INSTALL_DIR="$ROOT/nolist" REELBOLT_RELEASES_API="$ROOT/listing-nocli.json" PATH="$SSH_PATH" sh "$SCRIPT" >"$ROOT/out" 2>&1
rc=$?
expect_refusal "a listing without a cli release fails and installs nothing" "$ROOT/nolist" 'no CLI release found'

PATH="$SSH_PATH" sh "$SCRIPT" --install-dir "$ROOT/flagdir" --version "v${VERSION}" >"$ROOT/out" 2>&1
rc=$?
if [ "$rc" -eq 0 ] && installs "$ROOT/flagdir" && grep -q "install reelbolt into $ROOT/flagdir" "$ROOT/out" && grep -q 'PATH' "$ROOT/out"; then
  check "--version pins, --install-dir is honoured, the plan is printed and PATH is hinted" ok
else
  check "--version pins, --install-dir is honoured, the plan is printed and PATH is hinted" no
fi

REELBOLT_INSTALL_DIR="$ROOT/badver" PATH="$SSH_PATH" sh "$SCRIPT" --version '1.0;rm -rf x' >"$ROOT/out" 2>&1
rc=$?
expect_refusal "a version with shell characters is rejected" "$ROOT/badver" 'unexpected characters'

REELBOLT_INSTALL_DIR="$ROOT/darwin" PATH="$ROOT/darwinbin:$SSH_PATH" sh "$SCRIPT" >"$ROOT/out" 2>&1
rc=$?
if [ "$rc" -eq 0 ] && installs "$ROOT/darwin" && grep -q "reelbolt_${VERSION}_darwin_arm64.tar.gz" "$ROOT/out"; then
  check "darwin arm64 is mapped to reelbolt_X_darwin_arm64.tar.gz" ok
else
  check "darwin arm64 is mapped to reelbolt_X_darwin_arm64.tar.gz" no
fi

REELBOLT_INSTALL_DIR="$ROOT/nossh-dir" PATH="$NOSSH_PATH" sh "$SCRIPT" --version "$VERSION" >"$ROOT/out" 2>&1
rc=$?
expect_refusal "without ssh-keygen it fails closed and installs nothing" "$ROOT/nossh-dir" 'ssh-keygen is required'

REELBOLT_INSTALL_DIR="$ROOT/placeholder" REELBOLT_TEST_ALLOWED_SIGNERS='' PATH="$SSH_PATH" sh "$ROOT/ph/install.sh" --version "$VERSION" >"$ROOT/out" 2>&1
rc=$?
expect_refusal "the placeholder key fails closed with a clear message" "$ROOT/placeholder" 'no signing key'

REELBOLT_INSTALL_DIR="$ROOT/optout" REELBOLT_TEST_ALLOWED_SIGNERS='' PATH="$NOSSH_PATH" sh "$ROOT/ph/install.sh" --version "$VERSION" --insecure-skip-signature >"$ROOT/out" 2>&1
rc=$?
if [ "$rc" -eq 0 ] && installs "$ROOT/optout" && grep -q 'WARNING.*NOT verified' "$ROOT/out"; then
  check "--insecure-skip-signature installs with a loud warning" ok
else
  check "--insecure-skip-signature installs with a loud warning" no
fi

REELBOLT_INSTALL_DIR="$ROOT/optoutenv" REELBOLT_INSECURE_SKIP_SIGNATURE=1 PATH="$NOSSH_PATH" sh "$SCRIPT" --version "$VERSION" >"$ROOT/out" 2>&1
rc=$?
if [ "$rc" -eq 0 ] && installs "$ROOT/optoutenv" && grep -q 'WARNING.*NOT verified' "$ROOT/out"; then
  check "REELBOLT_INSECURE_SKIP_SIGNATURE=1 is the same opt-out" ok
else
  check "REELBOLT_INSECURE_SKIP_SIGNATURE=1 is the same opt-out" no
fi

sign "$ROOT/other.key"
REELBOLT_INSTALL_DIR="$ROOT/wrongkey" PATH="$SSH_PATH" sh "$SCRIPT" --version "$VERSION" >"$ROOT/out" 2>&1
rc=$?
expect_refusal "a signature from another key fails and installs nothing" "$ROOT/wrongkey" 'does not verify'
sign "$ROOT/release.key"

mv "$REL/SHA256SUMS.sig" "$ROOT/sig.keep"
REELBOLT_INSTALL_DIR="$ROOT/nosig" PATH="$SSH_PATH" sh "$SCRIPT" --version "$VERSION" >"$ROOT/out" 2>&1
rc=$?
expect_refusal "a missing SHA256SUMS.sig fails closed and installs nothing" "$ROOT/nosig" 'could not read'
mv "$ROOT/sig.keep" "$REL/SHA256SUMS.sig"

cp "$REL/SHA256SUMS" "$ROOT/SHA256SUMS.keep"
printf '%s  reelbolt_%s_linux_%s.tar.gz\n' "$(printf evil | sha256sum | cut -d ' ' -f 1)" "$VERSION" "$ARCH" > "$REL/SHA256SUMS"
REELBOLT_INSTALL_DIR="$ROOT/tampered-sums" PATH="$SSH_PATH" sh "$SCRIPT" --version "$VERSION" >"$ROOT/out" 2>&1
rc=$?
expect_refusal "a tampered SHA256SUMS fails the signature and installs nothing" "$ROOT/tampered-sums" 'does not verify'
cp "$ROOT/SHA256SUMS.keep" "$REL/SHA256SUMS"

REELBOLT_INSTALL_DIR="$ROOT/nover" PATH="$SSH_PATH" sh "$SCRIPT" --version 1.2.3 >"$ROOT/out" 2>&1
rc=$?
if [ "$rc" -ne 0 ] && [ ! -e "$ROOT/nover" ]; then
  check "a release directory without the files installs nothing" ok
else
  check "a release directory without the files installs nothing" no
fi

: > "$REL/SHA256SUMS"
sign "$ROOT/release.key"
REELBOLT_INSTALL_DIR="$ROOT/unlisted" PATH="$SSH_PATH" sh "$SCRIPT" --version "$VERSION" >"$ROOT/out" 2>&1
rc=$?
expect_refusal "an archive missing from a signed SHA256SUMS installs nothing" "$ROOT/unlisted" 'not listed in SHA256SUMS'
cp "$ROOT/SHA256SUMS.keep" "$REL/SHA256SUMS"
sign "$ROOT/release.key"

printf 'tampered' >> "$REL/reelbolt_${VERSION}_linux_${ARCH}.tar.gz"
REELBOLT_INSTALL_DIR="$ROOT/badsum" PATH="$SSH_PATH" sh "$SCRIPT" --version "$VERSION" >"$ROOT/out" 2>&1
rc=$?
expect_refusal "a validly signed SHA256SUMS still rejects a tampered archive" "$ROOT/badsum" 'checksum mismatch'

sh "$SCRIPT" --version >/dev/null 2>&1
rc=$?
if [ "$rc" -ne 0 ]; then
  check "--version without a value is a usage error" ok
else
  check "--version without a value is a usage error" no
fi

if sh "$ROOT/ph/scripts/check-release-key.sh" >/dev/null 2>&1; then
  check "check-release-key.sh fails while the placeholder is present" no
else
  check "check-release-key.sh fails while the placeholder is present" ok
fi
if sh "$HERE/../scripts/check-release-key.sh" >/dev/null 2>&1; then
  check "check-release-key.sh passes with the real key embedded" ok
else
  check "check-release-key.sh passes with the real key embedded" no
fi
set -e

[ "$failures" -eq 0 ]
