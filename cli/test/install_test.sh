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
mkdir -p "$REL" "$ROOT/stage" "$ROOT/darwinbin" "$ROOT/nocosign" "$ROOT/withcosign"
printf '#!/bin/sh\necho fake reelbolt\n' > "$ROOT/stage/reelbolt"
chmod 755 "$ROOT/stage/reelbolt"
for target in "linux_${ARCH}" darwin_arm64 darwin_amd64; do
  tar -czf "$REL/reelbolt_${VERSION}_${target}.tar.gz" -C "$ROOT/stage" reelbolt
done
(cd "$REL" && sha256sum ./*.tar.gz | sed 's| \./| |' > SHA256SUMS)

cat > "$ROOT/listing.json" <<LISTING
[
  {"tag_name": "runner-v0.3.0", "prerelease": true},
  {"tag_name": "cli/v9.9.8", "prerelease": false},
  {"tag_name": "cli/v10.0.0-rc.1", "prerelease": true},
  {"tag_name": "cli/v9.9.7", "prerelease": false},
  {"tag_name": "cli/v${VERSION}", "prerelease": false}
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
  ln -s "$(command -v "$tool")" "$ROOT/nocosign/$tool"
  ln -s "$(command -v "$tool")" "$ROOT/withcosign/$tool"
done
cat > "$ROOT/withcosign/cosign" <<'COSIGN'
#!/bin/sh
printf '%s\n' "$*" >> "$COSIGN_LOG"
[ "${FAKE_COSIGN:-ok}" = ok ]
COSIGN
chmod 755 "$ROOT/withcosign/cosign"
NOCOSIGN_PATH="$ROOT/nocosign"
COSIGN_PATH="$ROOT/withcosign"
export COSIGN_LOG="$ROOT/cosign.log"
printf 'fake sigstore bundle\n' > "$REL/SHA256SUMS.sigstore.bundle"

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

set +e

run() {
  dir="$1"
  shift
  REELBOLT_INSTALL_DIR="$dir" "$@" >"$ROOT/out" 2>&1
  rc=$?
}

: > "$COSIGN_LOG"
run "$ROOT/latest" env PATH="$COSIGN_PATH" sh "$SCRIPT"
if [ "$rc" -eq 0 ] && installs "$ROOT/latest" && grep -q "reelbolt ${VERSION} " "$ROOT/out" && grep -q 'Cosign signature verified' "$ROOT/out" && ! grep -q 'NOTE\|WARNING' "$ROOT/out"; then
  check "good release: latest is resolved, cosign verifies and the CLI installs" ok
else
  check "good release: latest is resolved, cosign verifies and the CLI installs" no
fi

if grep -q -- '--certificate-oidc-issuer https://token.actions.githubusercontent.com' "$COSIGN_LOG" \
  && grep -q -- 'cli-release\\.yml@refs/tags/cli/v9\\.9\\.9\$' "$COSIGN_LOG" \
  && grep -q -- '\^https://github\\.com/ReelBolt/reelbolt/' "$COSIGN_LOG" \
  && grep -q -- 'verify-blob --bundle .*SHA256SUMS.sigstore.bundle' "$COSIGN_LOG"; then
  check "cosign is called with the pinned workflow identity, issuer and bundle" ok
else
  check "cosign is called with the pinned workflow identity, issuer and bundle" no
fi

: > "$COSIGN_LOG"
run "$ROOT/localbase" env PATH="$COSIGN_PATH" REELBOLT_RELEASE_BASE="$REL" sh "$SCRIPT" --version "$VERSION"
if [ "$rc" -eq 0 ] && grep -q 'cli-release\\.yml@refs/tags/cli/v9\\.9\\.9\$' "$COSIGN_LOG"; then
  check "the test base override does not weaken the pinned identity" ok
else
  check "the test base override does not weaken the pinned identity" no
fi

run "$ROOT/nolist" env PATH="$COSIGN_PATH" REELBOLT_RELEASES_API="$ROOT/listing-nocli.json" sh "$SCRIPT"
expect_refusal "a listing without a cli release fails and installs nothing" "$ROOT/nolist" 'no CLI release found'

run "$ROOT/flagdir" env PATH="$COSIGN_PATH" sh "$SCRIPT" --install-dir "$ROOT/flagdir" --version "v${VERSION}"
if [ "$rc" -eq 0 ] && installs "$ROOT/flagdir" && grep -q "install reelbolt into $ROOT/flagdir" "$ROOT/out" && grep -q 'PATH' "$ROOT/out"; then
  check "--version pins, --install-dir is honoured, the plan is printed and PATH is hinted" ok
else
  check "--version pins, --install-dir is honoured, the plan is printed and PATH is hinted" no
fi

run "$ROOT/badver" env PATH="$COSIGN_PATH" sh "$SCRIPT" --version '1.0;rm -rf x'
expect_refusal "a version with shell characters is rejected" "$ROOT/badver" 'unexpected characters'

run "$ROOT/darwin" env PATH="$ROOT/darwinbin:$COSIGN_PATH" sh "$SCRIPT"
if [ "$rc" -eq 0 ] && installs "$ROOT/darwin" && grep -q "reelbolt_${VERSION}_darwin_arm64.tar.gz" "$ROOT/out"; then
  check "darwin arm64 is mapped to reelbolt_X_darwin_arm64.tar.gz" ok
else
  check "darwin arm64 is mapped to reelbolt_X_darwin_arm64.tar.gz" no
fi

run "$ROOT/nocosign-dir" env PATH="$NOCOSIGN_PATH" sh "$SCRIPT" --version "$VERSION"
expect_refusal "without cosign it is refused by default and installs nothing" "$ROOT/nocosign-dir" 'cosign is required.*--insecure-skip-signature'

run "$ROOT/cosignfail" env PATH="$COSIGN_PATH" FAKE_COSIGN=fail sh "$SCRIPT" --version "$VERSION"
expect_refusal "a failing cosign verification is refused and installs nothing" "$ROOT/cosignfail" 'cosign signature of SHA256SUMS does not verify'

run "$ROOT/skipcosign" env PATH="$COSIGN_PATH" FAKE_COSIGN=fail sh "$SCRIPT" --version "$VERSION" --insecure-skip-signature
if [ "$rc" -eq 0 ] && installs "$ROOT/skipcosign" && grep -q 'WARNING.*NOT verified' "$ROOT/out"; then
  check "--insecure-skip-signature installs with a loud warning" ok
else
  check "--insecure-skip-signature installs with a loud warning" no
fi

run "$ROOT/skipenv" env PATH="$NOCOSIGN_PATH" REELBOLT_INSECURE_SKIP_SIGNATURE=1 sh "$SCRIPT" --version "$VERSION"
if [ "$rc" -eq 0 ] && installs "$ROOT/skipenv" && grep -q 'WARNING.*NOT verified' "$ROOT/out"; then
  check "REELBOLT_INSECURE_SKIP_SIGNATURE=1 is the same opt-out" ok
else
  check "REELBOLT_INSECURE_SKIP_SIGNATURE=1 is the same opt-out" no
fi

mv "$REL/SHA256SUMS.sigstore.bundle" "$ROOT/bundle.keep"
run "$ROOT/nobundle" env PATH="$COSIGN_PATH" sh "$SCRIPT" --version "$VERSION"
expect_refusal "a missing bundle with cosign installed fails closed" "$ROOT/nobundle" 'could not read'
mv "$ROOT/bundle.keep" "$REL/SHA256SUMS.sigstore.bundle"

cp "$REL/SHA256SUMS" "$ROOT/SHA256SUMS.keep"
: > "$REL/SHA256SUMS"
run "$ROOT/unlisted" env PATH="$COSIGN_PATH" sh "$SCRIPT" --version "$VERSION"
expect_refusal "an archive missing from SHA256SUMS installs nothing" "$ROOT/unlisted" 'not listed in SHA256SUMS'
cp "$ROOT/SHA256SUMS.keep" "$REL/SHA256SUMS"

run "$ROOT/nover" env PATH="$COSIGN_PATH" sh "$SCRIPT" --version 1.2.3
if [ "$rc" -ne 0 ] && [ ! -e "$ROOT/nover" ]; then
  check "a release directory without the files installs nothing" ok
else
  check "a release directory without the files installs nothing" no
fi

printf 'tampered' >> "$REL/reelbolt_${VERSION}_linux_${ARCH}.tar.gz"
run "$ROOT/badsum" env PATH="$COSIGN_PATH" sh "$SCRIPT" --version "$VERSION"
expect_refusal "a tampered archive is refused even when cosign passes" "$ROOT/badsum" 'checksum mismatch'

mkdir -p "$ROOT/bados" "$ROOT/badarch"
printf '#!/bin/sh\ncase "$1" in -s) echo FreeBSD ;; *) echo amd64 ;; esac\n' > "$ROOT/bados/uname"
printf '#!/bin/sh\ncase "$1" in -s) echo Linux ;; *) echo riscv64 ;; esac\n' > "$ROOT/badarch/uname"
chmod 755 "$ROOT/bados/uname" "$ROOT/badarch/uname"
run "$ROOT/unknownos" env PATH="$ROOT/bados:$COSIGN_PATH" sh "$SCRIPT" --version "$VERSION"
expect_refusal "an unknown operating system is refused cleanly and installs nothing" "$ROOT/unknownos" 'supports Linux and macOS'
run "$ROOT/unknownarch" env PATH="$ROOT/badarch:$COSIGN_PATH" sh "$SCRIPT" --version "$VERSION"
expect_refusal "an unknown architecture is refused cleanly and installs nothing" "$ROOT/unknownarch" 'unsupported architecture riscv64'

sh "$SCRIPT" --version >/dev/null 2>&1
rc=$?
if [ "$rc" -ne 0 ]; then
  check "--version without a value is a usage error" ok
else
  check "--version without a value is a usage error" no
fi
set -e

[ "$failures" -eq 0 ]
